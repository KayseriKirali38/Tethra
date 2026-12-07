using System.Globalization;

namespace Tethra.Media;

/// <summary>Tiny local log at %LOCALAPPDATA%\Tethra\tethra.log (never leaves the PC). Rate-limited per message.</summary>
public static class Log
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, long> LastByKey = new(StringComparer.Ordinal);
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tethra", "tethra.log");

    public static void Write(string message, Exception? ex = null)
    {
        var key = ex?.GetType().FullName + message;
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (LastByKey.TryGetValue(key, out var last) && now - last < 5000) return; // same error at most every 5 s
            LastByKey[key] = now;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{(ex == null ? "" : " :: " + ex)}{Environment.NewLine}");
                File.AppendAllText(FilePath, line);
            }
            catch (IOException) { }
        }
    }
}
