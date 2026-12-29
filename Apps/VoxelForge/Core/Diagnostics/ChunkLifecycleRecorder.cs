using System.Diagnostics;

namespace VoxelForge.Native;

internal readonly record struct ChunkLifecycleEvent(
    long TimestampTicks,
    string Stage,
    int X,
    int Y,
    int Z,
    int Vertices,
    int Indices,
    string Detail);

internal static class ChunkLifecycleRecorder
{
    private const int Capacity = 512;
    private static readonly object Sync = new();
    private static readonly ChunkLifecycleEvent[] Events = new ChunkLifecycleEvent[Capacity];
    private static readonly Dictionary<(int X, int Y, int Z), HashSet<string>> Once = new();
    private static int _next;
    private static int _count;
    private static long _sequence;

    public static void Record(string stage, (int X, int Y, int Z) key,
        int vertices = 0, int indices = 0, string detail = "")
    {
        lock (Sync)
        {
            if (stage is "stream-removed" or "gpu-evicted")
                Once.Remove(key);
            Events[_next] = new ChunkLifecycleEvent(
                Stopwatch.GetTimestamp(), stage, key.X, key.Y, key.Z,
                vertices, indices, detail.Length > 180 ? detail[..180] : detail);
            _next = (_next + 1) % Capacity;
            if (_count < Capacity) _count++;
            _sequence++;
        }
    }

    public static void RecordOnce(string stage, (int X, int Y, int Z) key,
        int vertices = 0, int indices = 0, string detail = "")
    {
        if (TryClaim(stage, key)) Record(stage, key, vertices, indices, detail);
    }

    public static bool TryClaim(string stage, (int X, int Y, int Z) key)
    {
        lock (Sync)
        {
            if (!Once.TryGetValue(key, out HashSet<string>? stages))
            {
                if (Once.Count >= 8192) Once.Clear();
                Once.Add(key, stages = new HashSet<string>(StringComparer.Ordinal));
            }
            return stages.Add(stage);
        }
    }

    private static long _lastFrameRecordTicks;

    public static void RecordFrameIfDue(int resident, int drawable, int frustumCulled,
        int renderDistanceCulled, int caveCulled, int missingFarFallback)
    {
        long now = Stopwatch.GetTimestamp();
        long previous = Interlocked.Read(ref _lastFrameRecordTicks);
        if (previous != 0 && (now - previous) < Stopwatch.Frequency) return;
        if (Interlocked.CompareExchange(ref _lastFrameRecordTicks, now, previous) != previous) return;
        Record("draw-frame", (0, 0, 0), resident, drawable,
            $"frustum={frustumCulled}; distance={renderDistanceCulled}; cave={caveCulled}; missingFar={missingFarFallback}");
    }

    public static ChunkLifecycleEvent[] Snapshot()
    {
        lock (Sync)
        {
            var result = new ChunkLifecycleEvent[_count];
            int first = (_next - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
                result[i] = Events[(first + i) % Capacity];
            return result;
        }
    }

    public static string BuildReport()
    {
        ChunkLifecycleEvent[] events = Snapshot();
        if (events.Length == 0) return "No chunk lifecycle events recorded.";
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (ChunkLifecycleEvent entry in events)
            counts[entry.Stage] = counts.GetValueOrDefault(entry.Stage) + 1;
        var lines = new List<string>
        {
            $"Chunk lifecycle recorder: {events.Length} recent events (bounded ring {Capacity}); sequence {Interlocked.Read(ref _sequence)}.",
            "Stage counts: " + string.Join(", ", counts.Select(pair => $"{pair.Key}={pair.Value}")),
            "Recent events (oldest to newest):"
        };
        foreach (ChunkLifecycleEvent entry in events.TakeLast(18))
        {
            double ageMs = Math.Max(0, (Stopwatch.GetTimestamp() - entry.TimestampTicks) *
                1000.0 / Stopwatch.Frequency);
            lines.Add($"{ageMs:0}ms ago {entry.Stage} chunk=({entry.X},{entry.Y},{entry.Z}) " +
                $"vertices={entry.Vertices} indices={entry.Indices}" +
                (string.IsNullOrWhiteSpace(entry.Detail) ? "" : $" detail={entry.Detail}"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal static void ResetForTests()
    {
        lock (Sync)
        {
            Array.Clear(Events);
            _next = 0;
            _count = 0;
            _sequence = 0;
            _lastFrameRecordTicks = 0;
            Once.Clear();
        }
    }
}
