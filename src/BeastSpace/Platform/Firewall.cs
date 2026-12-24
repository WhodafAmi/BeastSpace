using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BeastSpace.Platform;

/// <summary>Брандмауэр Windows: разрешение для моста и поиск того, что ему мешает.</summary>
public static class Firewall
{
    private const string RuleName = "BeastSpace: мост";
    private const int Inbound = 1, Block = 0;

    /// <summary>
    /// Разрешает входящие на порт только из своей сети. Вызывать до открытия порта: иначе Windows покажет свой вопрос
    /// и сама создаст для программы запрещающее правило, а запрет сильнее любого разрешения.
    /// </summary>
    public static void Allow(int port)
    {
        if (!VirtualDisplayDriver.IsAdministrator) { Log.Warn("Брандмауэр: нет прав администратора, правило для моста не добавлено."); return; }
        Netsh($"delete rule name=\"{RuleName}\"");
        if (Netsh($"add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={port} remoteip=localsubnet program=\"{Environment.ProcessPath}\"") is var code and not 0)
            Log.Warn($"Правило брандмауэра не добавлено: код {code}.");
    }

    public static void Remove()
    {
        if (VirtualDisplayDriver.IsAdministrator) Netsh($"delete rule name=\"{RuleName}\"");
    }

    /// <summary>Есть ли включённые правила, которые запрещают входящие именно этой программе в текущих сетях.</summary>
    public static bool IsBlocked => Read(false, policy => BlockingRules(policy).Count > 0);

    /// <summary>Убирает запреты для этой программы. Только по явному согласию пользователя.</summary>
    public static void Unblock()
    {
        var names = Read([], policy =>
        {
            List<dynamic> rules = BlockingRules(policy);
            // Удаление в COM идёт по имени и задело бы одноимённые правила других программ, поэтому правило выключаем.
            foreach (var rule in rules) rule.Enabled = false;
            return rules.Select(r => (string)r.Name).ToList();
        });
        Log.Info($"Брандмауэр: выключено запрещающих правил для BeastSpace: {names.Count}.");
    }

    /// <summary>Почему другой компьютер может не достучаться; пусто, если помех не видно.</summary>
    public static string Problem() => Read("", policy =>
    {
        if (BlockingRules(policy).Count > 0) return "Брандмауэр Windows запрещает BeastSpace принимать подключения.";
        foreach (int profile in Profiles(policy))
            if ((bool)policy.FirewallEnabled[profile] && (bool)policy.BlockAllInboundTraffic[profile])
                return "В брандмауэре Windows включено «Блокировать все входящие подключения»: другой компьютер не подключится, пока это включено.";
        // 1 — правила задаёт политика организации, 2 — входящие запрещены целиком.
        if ((int)policy.LocalPolicyModifyState != 0) return "Брандмауэром управляет политика организации: разрешение для моста может не действовать.";
        if (ThirdParty() is { Count: > 0 } other) return $"Сетью управляет {string.Join(", ", other)}: если подключиться не удаётся, разрешите BeastSpace там.";
        return "";
    });

    private static IEnumerable<int> Profiles(dynamic policy)
    {
        int current = policy.CurrentProfileTypes;
        return new[] { 1, 2, 4 }.Where(p => (current & p) != 0);
    }

    private static List<dynamic> BlockingRules(dynamic policy)
    {
        var result = new List<dynamic>();
        int current = policy.CurrentProfileTypes;
        foreach (dynamic rule in policy.Rules)
        {
            if ((int)rule.Direction != Inbound || (int)rule.Action != Block || !(bool)rule.Enabled || ((int)rule.Profiles & current) == 0) continue;
            if (rule.ApplicationName is string app && string.Equals(Environment.ExpandEnvironmentVariables(app), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) result.Add(rule);
        }
        return result;
    }

    private static List<string> ThirdParty()
    {
        var names = new List<string>();
        if (Type.GetTypeFromProgID("HNetCfg.FwProducts") is not { } type) return names;
        foreach (dynamic product in (dynamic)Activator.CreateInstance(type)!) names.Add((string)product.DisplayName);
        return names;
    }

    private static T Read<T>(T fallback, Func<dynamic, T> read)
    {
        try
        {
            return Type.GetTypeFromProgID("HNetCfg.FwPolicy2") is { } type ? read(Activator.CreateInstance(type)!) : fallback;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or FileNotFoundException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            Log.Warn($"Брандмауэр: {e.Message}");
            return fallback;
        }
    }

    private static int Netsh(string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), $"advfirewall firewall {arguments}") { CreateNoWindow = true, UseShellExecute = false });
            return p is not null && p.WaitForExit(5000) ? p.ExitCode : -1;
        }
        catch (System.ComponentModel.Win32Exception e) { Log.Warn($"Брандмауэр: {e.Message}"); return -1; }
    }
}
