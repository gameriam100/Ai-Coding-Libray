using System.IO;

namespace VoxelForge.Native;

/// <summary>Keeps a copy of a world's save files before anything may replace them.</summary>
internal static class WorldBackup
{
    /// <summary>Copies the saves into a new Backup folder. Null when there was nothing to copy.</summary>
    public static string? Copy(string worldFolder)
    {
        var files = new List<string>();
        foreach (string name in new[] { "world.vxf", "autosave.manifest.json", "world.json" })
            if (File.Exists(Path.Combine(worldFolder, name))) files.Add(name);
        string chunks = Path.Combine(worldFolder, "AutosaveChunks");
        if (Directory.Exists(chunks))
            files.AddRange(Directory.EnumerateFiles(chunks).Select(file => Path.Combine("AutosaveChunks", Path.GetFileName(file))));
        if (files.Count == 0) return null;
        // An unchanged world already has its copy; do not fill the disk on every start.
        foreach (string existing in Directory.EnumerateDirectories(worldFolder, "Backup-*"))
            if (Holds(existing, worldFolder, files)) return existing;

        string stamp = Path.Combine(worldFolder, "Backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        string backup = stamp;
        for (int copy = 2; Directory.Exists(backup); copy++) backup = $"{stamp}-{copy}";
        foreach (string file in files)
        {
            string target = Path.Combine(backup, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(worldFolder, file), target);
        }
        return backup;
    }

    // world.json only names the world and is rewritten on every switch.
    private static bool Holds(string backup, string worldFolder, List<string> files)
    {
        int saves = 0;
        foreach (string file in files)
        {
            if (file == "world.json") continue;
            saves++;
            var source = new FileInfo(Path.Combine(worldFolder, file));
            var copy = new FileInfo(Path.Combine(backup, file));
            if (!copy.Exists || copy.Length != source.Length || copy.LastWriteTimeUtc != source.LastWriteTimeUtc)
                return false;
        }
        int copies = Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories)
            .Count(file => Path.GetFileName(file) != "world.json");
        return copies == saves;
    }
}
