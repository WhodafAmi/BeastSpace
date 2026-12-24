using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace;

/// <summary>Обновление из выпусков GitHub: проверка подписи, замена exe и перезапуск.</summary>
public static class Updater
{
    public const string Repository = "https://github.com/WhodafAmi/BeastSpace";
    private const long MaxSize = 400L << 20;
    // Другой источник нужен для проверки; подпись обязательна и для него.
    private static readonly string Releases = Environment.GetEnvironmentVariable("BEASTSPACE_RELEASES") ?? Repository + "/releases";
    private static readonly HttpClient Http = CreateClient();
    private static string Exe => Environment.ProcessPath!;

    public static Version Current => typeof(Updater).Assembly.GetName().Version!;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("BeastSpace");
        return c;
    }

    /// <summary>Новая версия или null, если стоит последняя.</summary>
    public static async Task<UpdateManifest?> CheckAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await Http.GetAsync($"{Releases}/latest/download/update.json", timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            var manifest = UpdateManifest.Parse(await response.Content.ReadAsStringAsync(timeout.Token), Certificate())
                ?? throw new InvalidOperationException("Описание обновления не прошло проверку подписи.");
            return manifest.IsNewerThan(Current) ? manifest : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { throw new InvalidOperationException($"Не удалось проверить обновления: {e.Message}", e); }
    }

    /// <summary>Скачивает новую версию рядом с текущей, сверяет хеш и ставит на её место. Старая остаётся как .old до следующего запуска.</summary>
    public static async Task InstallAsync(UpdateManifest update, Action<int> progress)
    {
        string fresh = Exe + ".new", old = Exe + ".old";
        try
        {
            using (var response = await Http.GetAsync($"{Releases}/download/v{update.Version}/BeastSpace.exe", HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0, done = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var source = await response.Content.ReadAsStreamAsync())
                await using (var target = File.Create(fresh))
                {
                    var buffer = new byte[1 << 17];
                    // Общий срок на файл уже идёт в HttpClient только до заголовков, поэтому тишину в потоке ограничиваем сами.
                    while (await source.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30)) is var n and > 0)
                    {
                        if ((done += n) > MaxSize) throw new InvalidOperationException("Файл обновления слишком большой.");
                        hash.AppendData(buffer, 0, n);
                        await target.WriteAsync(buffer.AsMemory(0, n));
                        if (total > 0) progress((int)(done * 100 / total));
                    }
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Скачанный файл повреждён или подменён. Обновление не установлено.");
            }
            File.Delete(old);
            // Запущенный exe нельзя перезаписать, но можно переименовать.
            File.Move(Exe, old);
            try { File.Move(fresh, Exe); }
            catch { File.Move(old, Exe); throw; }
            Log.Info($"Обновление {Current.ToString(3)} → {update.Version} установлено.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            throw new InvalidOperationException($"Обновление не установлено: {e.Message}", e);
        }
        finally { try { File.Delete(fresh); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Запускает новую копию: она дождётся выхода этой.</summary>
    public static void Restart(params string[] arguments)
    {
        var start = new ProcessStartInfo(Exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Exe)! };
        foreach (string a in (string[])["--after", Environment.ProcessId.ToString(), .. arguments]) start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
    }

    /// <summary>Первые шаги новой копии. Возвращает аргументы без служебных.</summary>
    public static string[] FinishRestart(string[] arguments)
    {
        if (arguments is ["--after", var id, .. var rest])
        {
            arguments = rest;
            try { using var p = Process.GetProcessById(int.Parse(id)); p.WaitForExit(60_000); }
            catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException) { }
        }
        try { File.Delete(Exe + ".old"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return arguments;
    }

    private static byte[] Certificate()
    {
        using var s = typeof(Updater).Assembly.GetManifestResourceStream("update.cer")!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
