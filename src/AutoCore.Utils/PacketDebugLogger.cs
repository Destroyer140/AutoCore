namespace AutoCore.Utils;

/// <summary>
/// Dedicated packet hex / layout trace (independent of LoggerConfig).
/// Written to data/packet_debug.log by default.
/// </summary>
public static class PacketDebugLogger
{
    private static readonly object Lock = new();
    private static string _logPath = Path.Combine(Environment.CurrentDirectory, "packet_debug.log");
    private static string _dumpDir = Path.Combine(Environment.CurrentDirectory, "packet_dumps");

    public static void SetLogPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _logPath = path;
    }

    public static void SetDumpDirectory(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _dumpDir = path;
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

    /// <summary>Write raw bytes alongside the rolling log for diff-friendly offline compare.</summary>
    public static string WriteBinaryDump(string tag, byte[] bytes)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(_dumpDir);
                var safeTag = string.Concat(tag.Select(c =>
                    Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                var fileName = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{safeTag}.bin";
                var path = Path.Combine(_dumpDir, fileName);
                File.WriteAllBytes(path, bytes);
                return path;
            }
            catch
            {
                return "";
            }
        }
    }
}