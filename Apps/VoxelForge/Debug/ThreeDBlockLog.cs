using System.IO;
using System.Text;

namespace VoxelForge.Native;

/// <summary>
/// Temporary log for vanishing 3D blocks. State changes are deduplicated and
/// written in the background so renderer and upload callbacks never wait on disk.
/// </summary>
internal static class ThreeDBlockLog
{
    private const int MaximumLines = 4000;
    private static readonly object Gate = new();
    private static readonly Dictionary<(string Stage, (int X, int Y, int Z) Chunk), (string State, int A, int B)> Last = new();
    private static readonly Queue<string> Pending = new();
    private static int _lines;
    private static bool _writerScheduled;
    private static bool _firstWrite = true;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoxelForge", "3d-blocks.log");

    public static void Note(string stage, (int X, int Y, int Z) chunk, string state, int a = 0, int b = 0)
    {
        bool scheduleWriter = false;
        lock (Gate)
        {
            var key = (stage, chunk);
            if (_lines >= MaximumLines || (Last.TryGetValue(key, out var old) && old == (state, a, b))) return;

            Last[key] = (state, a, b);
            Pending.Enqueue(
                $"{DateTime.Now:HH:mm:ss.fff} {stage} chunk={chunk} {state} {a}/{b}{Environment.NewLine}");
            _lines++;
            if (!_writerScheduled)
            {
                _writerScheduled = true;
                scheduleWriter = true;
            }
        }

        if (scheduleWriter && !ThreadPool.QueueUserWorkItem(static _ => DrainPending()))
        {
            lock (Gate) _writerScheduled = false;
            System.Diagnostics.Trace.WriteLine("3D block log worker could not be scheduled.");
        }
    }

    private static void DrainPending()
    {
        while (true)
        {
            StringBuilder batch = new();
            lock (Gate)
            {
                while (Pending.Count > 0)
                    batch.Append(Pending.Dequeue());

                if (batch.Length == 0)
                {
                    _writerScheduled = false;
                    return;
                }
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                if (_firstWrite) File.WriteAllText(FilePath, batch.ToString());
                else File.AppendAllText(FilePath, batch.ToString());
                _firstWrite = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine($"3D block log failed: {ex.Message}");
            }
        }
    }
}
