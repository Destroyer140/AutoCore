namespace AutoCore.Utils;

/// <summary>
/// Correlates outgoing guaranteed-ordered packet bursts with timestamps for ping spike diagnosis.
/// Writes to network_burst.log (always on, independent of LoggerConfig).
/// </summary>
public static class NetworkBurstLogger
{
    private const int BurstPacketThreshold = 6;
    private const int BurstWindowMs = 250;
    private const int MaxEventsRetained = 64;

    private static readonly object Lock = new();
    private static string _logPath = Path.Combine(Environment.CurrentDirectory, "network_burst.log");
    private static readonly Dictionary<long, ConnectionState> Connections = new();

    private sealed class PacketEvent
    {
        public long AtMs { get; init; }
        public string Opcode { get; init; }
        public int Bytes { get; init; }
        public string Tag { get; init; }
    }

    private sealed class ConnectionState
    {
        public string CharName { get; set; } = "?";
        public readonly Queue<PacketEvent> Recent = new();
    }

    public static void SetLogPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _logPath = path;
    }

    public static void Record(
        long playerCoid,
        string charName,
        string opcode,
        int bytes,
        string tag = null)
    {
        if (playerCoid <= 0)
            return;

        var now = Environment.TickCount64;

        lock (Lock)
        {
            if (!Connections.TryGetValue(playerCoid, out var state))
            {
                state = new ConnectionState();
                Connections[playerCoid] = state;
            }

            if (!string.IsNullOrWhiteSpace(charName))
                state.CharName = charName;

            WriteLine(
                "PACKET player={0} char={1} opcode={2} bytes={3}{4}",
                playerCoid,
                state.CharName,
                opcode,
                bytes,
                string.IsNullOrWhiteSpace(tag) ? "" : $" tag={tag}");

            state.Recent.Enqueue(new PacketEvent
            {
                AtMs = now,
                Opcode = opcode,
                Bytes = bytes,
                Tag = tag
            });

            while (state.Recent.Count > MaxEventsRetained)
                state.Recent.Dequeue();

            Prune(state, now);

            var window = state.Recent.Where(e => now - e.AtMs <= BurstWindowMs).ToList();
            if (window.Count != BurstPacketThreshold)
                return;

            var totalBytes = window.Sum(e => e.Bytes);
            var summary = string.Join(" | ", window.Select(e =>
                $"{e.Opcode}{(string.IsNullOrEmpty(e.Tag) ? "" : $"[{e.Tag}]")}:{e.Bytes}B"));

            WriteLine(
                "BURST player={0} char={1} packets={2} bytes={3} windowMs={4} :: {5}",
                playerCoid,
                state.CharName,
                window.Count,
                totalBytes,
                BurstWindowMs,
                summary);
        }
    }

    public static void LogEvent(long playerCoid, string charName, string message)
    {
        if (playerCoid <= 0)
            return;

        lock (Lock)
        {
            if (!Connections.TryGetValue(playerCoid, out var state))
            {
                state = new ConnectionState();
                Connections[playerCoid] = state;
            }

            if (!string.IsNullOrWhiteSpace(charName))
                state.CharName = charName;

            WriteLine("EVENT player={0} char={1} {2}", playerCoid, state.CharName, message);
        }
    }

    public static void ClearConnection(long playerCoid)
    {
        lock (Lock)
            Connections.Remove(playerCoid);
    }

    private static void Prune(ConnectionState state, long now)
    {
        while (state.Recent.Count > 0 && now - state.Recent.Peek().AtMs > BurstWindowMs * 4)
            state.Recent.Dequeue();
    }

    private static void WriteLine(string format, params object[] args)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {string.Format(format, args)}";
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