using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace;

/// <summary>Отправка журнала на GitHub. Ключей доступа в программе нет: заявку создаёт сам пользователь в своём браузере.</summary>
public sealed class LogSender
{
    /// <summary>GitHub отвечает ошибкой на ссылки длиннее примерно 7000 знаков.</summary>
    private const int MaxLink = 6000;
    private readonly string _id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3));
    private readonly string _report, _log;
    private int _next;

    public string Link { get; }

    public LogSender(string report, string log)
    {
        (_report, _log) = (Clean(report), Clean(log));
        Link = BuildLink(_report, _log, _id);
    }

    private static string Clean(string s) => LogReport.Clean(s, Environment.UserName, Environment.MachineName);

    public static string BuildLink(string report, string log, string id = "")
    {
        string head = $"{Updater.Repository}/issues/new?title={Uri.EscapeDataString($"Журнал {Updater.Current.ToString(3)} {DateTime.Now:yyyy-MM-dd HH:mm} {id}".TrimEnd())}&body=";
        string before = Uri.EscapeDataString("Нажмите Create / Submit.\n\n```beastlog\n"), after = Uri.EscapeDataString("\n```\n");
        return head + before + LogReport.Pack(Clean(report), Clean(log), MaxLink - head.Length - before.Length - after.Length) + after;
    }

    /// <summary>
    /// Открывает страницу. Каждый следующий вызов начинает с другого способа: если браузер не появился,
    /// программа об этом не узнает, а пользователь может нажать ещё раз.
    /// </summary>
    public string Open()
    {
        (string Name, Action Run)[] ways =
        [
            ("браузер через оболочку", () => ShellOpen(Browser(), $"\"{Link}\"")),
            ("браузер напрямую", () => Start(Browser(), $"\"{Link}\"")),
            ("страница через оболочку", () => ShellOpen(WritePage(), "")),
            ("страница через проводник", () => Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{WritePage()}\"")),
        ];
        for (int i = 0; i < ways.Length; i++)
        {
            var (name, run) = ways[_next++ % ways.Length];
            try
            {
                run();
                Log.Info($"Отправка журнала {_id}: {name}.");
                return name;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or COMException or IOException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                Log.Warn($"Отправка журнала {_id}: {name} не сработал ({e.Message.Trim()}).");
            }
        }
        throw new InvalidOperationException("Браузер не открылся. Скопируйте ссылку и вставьте её в браузер сами.");
    }

    /// <summary>Появилась ли заявка: список открыт всем, ключ не нужен.</summary>
    public async Task<bool> IsDeliveredAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("BeastSpace");
            string list = await http.GetStringAsync(Updater.Repository.Replace("https://github.com/", "https://api.github.com/repos/") + "/issues?state=all&per_page=10");
            return list.Contains(_id);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    /// <summary>Полный отчёт файлом: его можно передать любым другим способом.</summary>
    public string SaveFile()
    {
        string path = Path.Combine(Log.Folder, "report.txt");
        File.WriteAllText(path, $"{_report}\n{new string('─', 40)}\n{_log}");
        return path;
    }

    private string WritePage()
    {
        // Windows не открывает ссылки длиннее 2083 знаков, поэтому переход делает страница.
        string page = Path.Combine(Log.Folder, "send-log.html"), html = WebUtility.HtmlEncode(Link);
        File.WriteAllText(page, $"<!doctype html><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"0;url={html}\"><title>BeastSpace</title><a href=\"{html}\">Открыть отправку журнала</a>");
        return page;
    }

    /// <summary>Программа, которой Windows открывает https.</summary>
    internal static string Browser()
    {
        var path = new StringBuilder(1024);
        uint size = (uint)path.Capacity;
        int r = AssocQueryStringW(0, 2, "https", "open", path, ref size);
        return r == 0 && File.Exists(path.ToString()) && Path.GetFileName(path.ToString()).ToLowerInvariant() is not ("openwith.exe" or "launchwinapp.exe") ? path.ToString()
            : throw new InvalidOperationException($"браузер по умолчанию не определён, код 0x{r:X8}");
    }

    private static void Start(string file, string arguments) =>
        (Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false }) ?? throw new InvalidOperationException("процесс не создан")).Dispose();

    /// <summary>
    /// Просит рабочий стол Windows запустить программу от обычного пользователя. Мы работаем администратором,
    /// а браузер, запущенный администратором, может не открыться или не увидеть вход в GitHub.
    /// </summary>
    internal static void ShellOpen(string file, string arguments)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!)!;
                object place = 0, root = Type.Missing;
                int hwnd = 0;
                dynamic desktop = windows.FindWindowSW(ref place, ref root, 8, ref hwnd, 1) ?? throw new InvalidOperationException("рабочий стол Windows не отвечает");
                desktop.Document.Application.ShellExecute(file, arguments, "", "open", 1);
            }
            catch (Exception e) { error = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(8000)) throw new InvalidOperationException("рабочий стол Windows не ответил");
        if (error is not null) throw new InvalidOperationException(error.Message, error);
    }

    public static string ReadLog()
    {
        if (!File.Exists(Log.FilePath)) return "";
        using var file = new FileStream(Log.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // Больше этого в ссылку всё равно не войдёт даже после сжатия.
        file.Seek(-Math.Min(file.Length, 400_000), SeekOrigin.End);
        return new StreamReader(file).ReadToEnd();
    }

    [DllImport("shlwapi", CharSet = CharSet.Unicode)] private static extern int AssocQueryStringW(uint flags, uint kind, string assoc, string? extra, StringBuilder result, ref uint size);
}
