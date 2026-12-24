using System.Diagnostics;
using System.Net;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace;

/// <summary>Отправка журнала на GitHub. Ключей доступа в программе нет: заявку создаёт сам пользователь в своём браузере.</summary>
public static class LogSender
{
    /// <summary>GitHub отвечает ошибкой на ссылки длиннее примерно 7000 знаков.</summary>
    private const int MaxLink = 6000;

    public static string BuildLink(string report, string log)
    {
        string Clean(string s) => LogReport.Clean(s, Environment.UserName, Environment.MachineName);
        string head = $"{Updater.Repository}/issues/new?title={Uri.EscapeDataString($"Журнал {Updater.Current.ToString(3)} {DateTime.Now:yyyy-MM-dd HH:mm}")}&body=";
        string before = Uri.EscapeDataString("Нажмите Create / Submit.\n\n```beastlog\n"), after = Uri.EscapeDataString("\n```\n");
        return head + before + LogReport.Pack(Clean(report), Clean(log), MaxLink - head.Length - before.Length - after.Length) + after;
    }

    public static void Send(Session session)
    {
        string link = BuildLink(Diagnostics.Report(session), ReadLog());
        // Windows не открывает ссылки длиннее 2083 знаков, поэтому переход делает страница.
        // Explorer нужен, чтобы браузер не получил права администратора от нас.
        string page = Path.Combine(Log.Folder, "send-log.html");
        string html = WebUtility.HtmlEncode(link);
        File.WriteAllText(page, $"<!doctype html><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"0;url={html}\"><title>BeastSpace</title><a href=\"{html}\">Открыть отправку журнала</a>");
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{page}\"") { UseShellExecute = false })?.Dispose();
        Log.Info("Открыта отправка журнала.");
    }

    public static string ReadLog()
    {
        if (!File.Exists(Log.FilePath)) return "";
        using var file = new FileStream(Log.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // Больше этого в ссылку всё равно не войдёт даже после сжатия.
        file.Seek(-Math.Min(file.Length, 400_000), SeekOrigin.End);
        return new StreamReader(file).ReadToEnd();
    }
}
