using System.IO;

namespace VoxelForge.Native;

internal static class StampedFile
{
    /// <summary>
    /// Replaces <paramref name="destination"/> with what <paramref name="write"/> produces off
    /// this thread. The file is dated when this was called, not when the write ended, so a
    /// save committed meanwhile is the newer one.
    /// </summary>
    public static async Task ReplaceAsync(string destination, Action<Stream> write)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // The file system's own clock, the one the other saves are dated with.
            File.WriteAllBytes(temporary, []);
            DateTime started = File.GetLastWriteTimeUtc(temporary);
            await Task.Run(() =>
            {
                using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.Write, FileShare.None))
                    write(stream);
                File.SetLastWriteTimeUtc(temporary, started);
                File.Move(temporary, destination, true);
            });
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }
}
