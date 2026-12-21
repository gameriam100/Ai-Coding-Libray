using System.IO;

namespace VoxelForge.Native;

internal static class DiagnosticResultMaintenance
{
    public static void CleanupPreviousResults()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VoxelForge", "Diagnostics", "Results")
        };

        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? directory = new DirectoryInfo(start);
            for (int depth = 0; directory is not null && depth < 12; depth++, directory = directory.Parent)
            {
                string gitMarker = Path.Combine(directory.FullName, ".git");
                string appFolder = Path.Combine(directory.FullName, "Apps", "VoxelForge");
                if ((Directory.Exists(gitMarker) || File.Exists(gitMarker)) && Directory.Exists(appFolder))
                {
                    folders.Add(Path.Combine(appFolder, "Diagnostics", "Results"));
                    break;
                }
            }
        }

        foreach (string folder in folders)
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (string path in Directory.EnumerateFiles(folder, "diagnostic-*.json", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(path); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
