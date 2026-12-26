using BeastSpace.Core;

namespace BeastSpace.Platform;

/// <summary>Составляет раскладку рабочего стола Windows по расстановке экранов в пространстве.</summary>
public static class DesktopPlan
{
    /// <summary>Настоящие экраны компьютера как экраны пространства.</summary>
    public static List<ScreenConfig> HostScreens(IEnumerable<DisplayInfo> displays, string? glasses)
    {
        // Слева направо, как они стоят на столе.
        var hosts = displays.Where(d => d.IsHost && d.DeviceName != glasses).OrderBy(HomeX).ToList();
        var main = HostDisplay(hosts, "", glasses);
        return hosts.Select((d, i) => new ScreenConfig
        {
            Source = ScreenSource.Physical, Width = d.Width, Height = d.Height, Hz = Math.Max(24, d.Hz), ScalePercent = DisplayManager.GetScale(d.DeviceName),
            // Имя DISPLAYn может смениться, поэтому основной экран хранится без имени.
            SourceName = d == main ? "" : d.DeviceName, Name = hosts.Count == 1 ? "Экран ПК" : $"Экран ПК {i + 1}",
        }).ToList();
    }

    private static readonly string SavedPath = Path.Combine(Log.Folder, "desktop-before.json");

    /// <summary>
    /// Запоминает места настоящих дисплеев до первой перестановки. Хранится в файле: после сбоя раскладку вернёт следующий запуск.
    /// </summary>
    public static void Remember(IEnumerable<DisplayInfo> displays)
    {
        if (File.Exists(SavedPath) && _home.Count > 0) return;
        var places = displays.Where(d => !d.IsVirtual).Select(d => new Placement(d.DeviceName, d.Width, d.Height, d.Hz, d.X, d.Y, true)).ToList();
        _home = places.ToDictionary(p => p.Device, p => p.X);
        Directory.CreateDirectory(Log.Folder);
        File.WriteAllText(SavedPath, System.Text.Json.JsonSerializer.Serialize(places));
    }

    /// <summary>Порядок слева направо на настоящем столе. С появлением виртуальных мониторов Windows может всё переставить.</summary>
    private static int HomeX(DisplayInfo d) => _home.TryGetValue(d.DeviceName, out int x) ? x : d.X;
    private static Dictionary<string, int> _home = [];

    /// <summary>Возвращает настоящие дисплеи на прежние места: сама Windows этого не делает.</summary>
    public static void Restore()
    {
        if (!File.Exists(SavedPath)) return;
        try
        {
            var places = System.Text.Json.JsonSerializer.Deserialize<List<Placement>>(File.ReadAllText(SavedPath)) ?? [];
            var now = DisplayManager.GetDisplays();
            // Режим мог поменять сам пользователь: возвращаем только места.
            var back = places.Where(p => now.Any(d => d.DeviceName == p.Device && !d.IsVirtual)).Select(p => now.First(d => d.DeviceName == p.Device) is var d ? p with { Width = d.Width, Height = d.Height, Hz = d.Hz } : p).ToList();
            if (back.Count > 1 && !DisplayManager.IsArranged(back)) { DisplayManager.Arrange(back); Log.Info("Мониторы компьютера возвращены на прежние места."); }
        }
        catch (System.Text.Json.JsonException e) { Log.Warn($"Прежняя раскладка не прочитана: {e.Message}"); }
        File.Delete(SavedPath);
        _home = [];
    }

    public static DisplayInfo? HostDisplay(IReadOnlyList<DisplayInfo> displays, string name, string? glasses) => name.Length > 0
        ? displays.FirstOrDefault(d => d.DeviceName == name && d.DeviceName != glasses)
        : displays.Where(d => d.IsHost && d.DeviceName != glasses).OrderByDescending(d => d.Primary).ThenBy(d => d.X).FirstOrDefault();

    public static void ResolveHosts(Workspace ws, IReadOnlyList<DisplayInfo> displays, string? glasses) =>
        PhysicalSources.Resolve(ws.Screens, displays.Where(d => d.IsHost && d.DeviceName != glasses)
            .OrderByDescending(d => d.Primary).ThenBy(d => d.X).Select(d => d.DeviceName).ToArray());

    /// <param name="arrange">false — только режимы виртуальных мониторов, места остаются прежними.</param>
    public static List<Placement> Build(Workspace workspace, IReadOnlyList<DisplayInfo> displays, string? glasses, bool arrange)
    {
        workspace = workspace.Clone();
        ResolveHosts(workspace, displays, glasses);
        var items = new List<(ScreenConfig Screen, DisplayInfo Display)>();
        var space = new List<ScreenConfig>();
        foreach (var s in workspace.Screens.Where(s => s.Enabled && s.Source != ScreenSource.Window))
        {
            var d = s.Source == ScreenSource.Virtual ? VirtualDisplayDriver.DisplayOf(s, displays) : HostDisplay(displays, s.SourceName, glasses);
            if (d is null || items.Any(i => i.Display.DeviceName == d.DeviceName)) continue;
            var c = s.Clone();
            if (s.Source == ScreenSource.Physical) (c.Width, c.Height) = (d.Width, d.Height);
            items.Add((c, d));
            space.Add(c);
        }
        Placement At(ScreenConfig s, DisplayInfo d, int x, int y) => s.Source == ScreenSource.Virtual ? new(d.DeviceName, s.Width, s.Height, s.Hz, x, y) : new(d.DeviceName, d.Width, d.Height, d.Hz, x, y, true);
        if (!arrange) return items.Where(i => i.Screen.Source == ScreenSource.Virtual).Select(i => At(i.Screen, i.Display, i.Display.X, i.Display.Y)).ToList();

        // Экраны, которых в пространстве нет, всё равно стоят на столе: считаем, что они под остальными.
        var hidden = displays.Where(d => d.IsHost && d.DeviceName != glasses && items.All(i => i.Display.DeviceName != d.DeviceName)).OrderBy(HomeX).ToList();
        var extra = hidden.Select(d => new ScreenConfig { Source = ScreenSource.Physical, Width = d.Width, Height = d.Height }).ToList();
        Layouts.AddHost(space, extra, workspace.Surface, workspace.FovDiagonal);
        items.AddRange(extra.Zip(hidden));
        if (items.Count == 0) return [];

        // Основной дисплей Windows — всегда тот, что стоит в (0, 0). Очки основными быть не должны.
        items = [.. items.OrderByDescending(i => i.Display.Primary).ThenByDescending(i => i.Display.IsHost)];
        var places = DesktopLayout.Arrange(items.Select(i => i.Screen).ToList(), workspace.Surface);
        var result = items.Select((i, n) => At(i.Screen, i.Display, places[n].X, places[n].Y)).ToList();
        if (displays.FirstOrDefault(d => d.DeviceName == glasses) is { } g)
        {
            var (x, y) = DesktopLayout.Corner(result.Select(p => (p.X, p.Y, p.Width, p.Height)));
            result.Add(new(g.DeviceName, g.Width, g.Height, g.Hz, x, y, true));
        }
        return result;
    }
}
