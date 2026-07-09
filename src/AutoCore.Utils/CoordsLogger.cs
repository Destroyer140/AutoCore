namespace AutoCore.Utils;

/// <summary>
/// Dedicated persistent log for in-game /coords probes, written to coords.log alongside the
/// mission-sync log (so the player can spam /coords and the readings land in a file instead of
/// only the in-game chat). Always written, independent of LoggerConfig.
/// </summary>
public static class CoordsLogger
{
    private static readonly object Lock = new();

    private static string ResolvePath()
    {
        // Co-locate with mission_sync.log (the launcher points that at the data/ dir).
        var dir = Path.GetDirectoryName(MissionSyncLogger.LogPath);
        return string.IsNullOrEmpty(dir)
            ? "coords.log"
            : Path.Combine(dir, "coords.log");
    }

    public static void Log(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
        lock (Lock)
        {
            try
            {
                var path = ResolvePath();
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch
            {
                // never break gameplay for logging
            }
        }
    }
}
