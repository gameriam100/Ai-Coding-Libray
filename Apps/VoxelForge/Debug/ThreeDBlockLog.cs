using System.IO;

namespace VoxelForge.Native;

/// <summary>
/// Temporary log for vanishing 3D blocks. A line is written only when a chunk's state
/// changes, so it stays small and costs nothing on unchanged frames.
/// </summary>
internal static class ThreeDBlockLog
{
    private const int MaximumLines = 4000;
    private static readonly object Gate = new();
    private static readonly Dictionary<(string Stage, (int X, int Y, int Z) Chunk), (string State, int A, int B)> Last = new();
    private static int _lines;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoxelForge", "3d-blocks.log");

    public static void Note(string stage, (int X, int Y, int Z) chunk, string state, int a = 0, int b = 0)
    {
        lock (Gate)
        {
            var key = (stage, chunk);
            if (_lines >= MaximumLines || (Last.TryGetValue(key, out var old) && old == (state, a, b))) return;
            Last[key] = (state, a, b);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string line = $"{DateTime.Now:HH:mm:ss.fff} {stage} chunk={chunk} {state} {a}/{b}{Environment.NewLine}";
                if (_lines == 0) File.WriteAllText(FilePath, line);
                else File.AppendAllText(FilePath, line);
                _lines++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine($"3D block log failed: {ex.Message}");
            }
        }
    }
}
