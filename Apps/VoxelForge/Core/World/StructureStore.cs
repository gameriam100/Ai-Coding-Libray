using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace VoxelForge.Native;

/// <summary>What the structure list shows; the clip itself is read only when used.</summary>
internal sealed record StructureInfo(string FilePath, string Name, int SizeX, int SizeY, int SizeZ, int BlockCount, DateTime SavedAt)
{
    public string Summary => $"{SizeX} \u00D7 {SizeY} \u00D7 {SizeZ}" + (BlockCount > 0 ? $"  \u00B7  {BlockCount:N0}" : "");
}

/// <summary>
/// The structure folder. Listing and loading never change a file, there is no limit on
/// the number of structures, writes are atomic and removing only moves to "Deleted".
/// </summary>
internal static class StructureStore
{
    public const string RemovedFolderName = "Deleted";

    public static List<StructureInfo> List(string folder)
    {
        var found = new List<StructureInfo>();
        if (!Directory.Exists(folder)) return found;
        foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                using FileStream stream = File.OpenRead(file);
                Header? header = JsonSerializer.Deserialize<Header>(stream, Options);
                if (header?.Size is not { Length: 3 } size || !VoxelClip.FitsLimit(size[0], size[1], size[2])) continue;
                string name = string.IsNullOrWhiteSpace(header.Name) ? "Structure" : header.Name.Trim();
                found.Add(new StructureInfo(file, name, size[0], size[1], size[2], Math.Max(0, header.BlockCount), header.SavedAt));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
        found.Sort((a, b) => b.SavedAt.CompareTo(a.SavedAt));
        return found;
    }

    public static VoxelClip Load(string filePath) => VoxelClip.FromJson(File.ReadAllText(filePath));

    /// <summary>Writes the clip to a new file and returns its path.</summary>
    public static string Save(string folder, VoxelClip clip)
    {
        Directory.CreateDirectory(folder);
        string name = clip.Name;
        foreach (char invalid in "<>:\"/\\|?*") name = name.Replace(invalid, '_');
        foreach (char control in Path.GetInvalidFileNameChars()) name = name.Replace(control, '_');
        if (string.IsNullOrWhiteSpace(name)) name = "Structure";
        if (name.Length > 40) name = name[..40];
        string path = Path.Combine(folder, $"{name}-{clip.Id[..Math.Min(8, clip.Id.Length)]}.json");
        path = Unused(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, clip.ToJson());
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return path;
    }

    /// <summary>Takes a structure out of the list; the file is kept in the Deleted folder.</summary>
    public static string Remove(string filePath)
    {
        string folder = Path.Combine(Path.GetDirectoryName(filePath)!, RemovedFolderName);
        Directory.CreateDirectory(folder);
        string target = Unused(Path.Combine(folder, Path.GetFileName(filePath)));
        File.Move(filePath, target);
        return target;
    }

    private static string Unused(string path)
    {
        string candidate = path;
        for (int copy = 2; File.Exists(candidate); copy++)
            candidate = Path.Combine(Path.GetDirectoryName(path)!,
                $"{Path.GetFileNameWithoutExtension(path)}-{copy}{Path.GetExtension(path)}");
        return candidate;
    }

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private sealed class Header
    {
        public string? Name { get; set; }
        public int[]? Size { get; set; }
        public int BlockCount { get; set; }
        public DateTime SavedAt { get; set; }
    }
}
