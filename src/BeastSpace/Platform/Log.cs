namespace BeastSpace.Platform;

public static class Log
{
    private static readonly Lock Gate = new();
    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BeastSpace");
    public static readonly string FilePath = Path.Combine(Folder, "log.txt");
    public static event Action<string>? Written;

    public static void Info(string text) => Write("INFO", text);
    public static void Warn(string text) => Write("WARN", text);
    public static void Error(string text, Exception? e = null) => Write("ERROR", e is null ? text : $"{text}: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");

    private static void Write(string level, string text)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {text}";
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 2_000_000) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        Written?.Invoke(line);
    }
}
