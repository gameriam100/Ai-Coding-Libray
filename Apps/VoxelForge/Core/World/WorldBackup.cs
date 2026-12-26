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
}
