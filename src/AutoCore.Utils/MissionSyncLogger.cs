namespace AutoCore.Utils;

/// <summary>
/// Dedicated mission-sync trace log (always written, independent of LoggerConfig).
/// </summary>
public static class MissionSyncLogger
{
    private static readonly object Lock = new();
    private static string _logPath = Path.Combine(
        Environment.CurrentDirectory,
        "mission_sync.log");

    public static string LogPath => _logPath;

    public static void SetLogPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _logPath = Path.GetFullPath(path);
    }

    public static void Log(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
        lock (Lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch
            {
                // never break gameplay for logging
            }
        }
    }

    public static void Log(string format, params object[] args) =>
        Log(string.Format(format, args));
}