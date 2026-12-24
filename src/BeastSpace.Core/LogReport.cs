using System.Buffers.Text;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BeastSpace.Core;

/// <summary>Отчёт для отправки разработчику. Он попадает в публичный репозиторий, поэтому личное вычищается.</summary>
public static partial class LogReport
{
    public static string Clean(string text, string user, string machine)
    {
        text = BridgeSecret().Replace(text, "<код>");
        text = Email().Replace(text, "<почта>");
        text = UserFolder().Replace(text, "$1<имя>");
        text = Address().Replace(text, m => IPAddress.TryParse(m.Value, out var ip) && IsPublic(ip) ? "<адрес>" : m.Value);
        foreach (string name in new[] { user, machine })
            if (name.Length > 2) text = Regex.Replace(text, $@"(?<!\w){Regex.Escape(name)}(?!\w)", "<имя>", RegexOptions.IgnoreCase);
        return text;
    }

    /// <summary>Сжимает заголовок и конец журнала так, чтобы результат уместился в ссылку.</summary>
    public static string Pack(string header, string log, int maxChars)
    {
        string[] lines = log.Split('\n');
        int from = 0, to = lines.Length;
        while (from < to)
        {
            int skip = (from + to) / 2;
            if (Encode(header, lines[skip..]).Length <= maxChars) to = skip; else from = skip + 1;
        }
        return Encode(header, lines[from..]);
    }

    public static string Unpack(string packed)
    {
        using var gzip = new GZipStream(new MemoryStream(Base64Url.DecodeFromChars(packed)), CompressionMode.Decompress);
        return new StreamReader(gzip, Encoding.UTF8).ReadToEnd();
    }

    private static string Encode(string header, string[] lines)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize)) gzip.Write(Encoding.UTF8.GetBytes(header + "\n" + string.Join('\n', lines)));
        return Base64Url.EncodeToString(output.ToArray());
    }

    private static bool IsPublic(IPAddress ip) => ip.GetAddressBytes() is [var a, var b, ..] && !(a is 0 or 10 or 127 || a == 192 && b == 168 || a == 172 && b is >= 16 and < 32 || a == 169 && b == 254);

    [GeneratedRegex(@"\b[0-9A-Z]{4}(-[0-9A-Z]{4}){3}\b|\b[0-9A-HJKMNP-TV-Z]{16}\b", RegexOptions.IgnoreCase)] private static partial Regex BridgeSecret();
    [GeneratedRegex(@"[\w.+-]+@[\w-]+(\.[\w-]+)+")] private static partial Regex Email();
    [GeneratedRegex(@"([\\/]Users[\\/])[^\\/\r\n:""]+", RegexOptions.IgnoreCase)] private static partial Regex UserFolder();
    [GeneratedRegex(@"(?<![\d.])\d{1,3}(\.\d{1,3}){3}(?![\d.])")] private static partial Regex Address();
}
