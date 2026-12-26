using System.Xml.Linq;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class AssetDiagnostics
{
    public static void RunAll()
    {
        BuiltInAndLoose();
        ProjectEmbedsEveryFile();
    }

    private static void BuiltInAndLoose()
    {
        string folder = Directory.CreateTempSubdirectory("vf-assets-").FullName;
        try
        {
            var builtIn = typeof(AssetDiagnostics).Assembly;
            using (var reader = new StreamReader(AssetSource.Open(folder, builtIn, AssetSource.SkyConfig)))
                Require(reader.ReadToEnd().Contains("skybox"), "an empty folder reads the built-in file");

            Directory.CreateDirectory(Path.Combine(folder, "Sky"));
            File.WriteAllText(Path.Combine(folder, "Sky", "sky.config.json"), "edited");
            using (var reader = new StreamReader(AssetSource.Open(folder, builtIn, AssetSource.SkyConfig)))
                Require(reader.ReadToEnd() == "edited", "a file next to the program wins");

            // A shader left beside the exe by an older version is ignored.
            Directory.CreateDirectory(Path.Combine(folder, "Sky", "Shaders"));
            File.WriteAllText(Path.Combine(folder, "Sky", "Shaders", "skybox.frag"), "old shader");
            using (var reader = new StreamReader(AssetSource.Open(folder, builtIn, AssetSource.SkyFragmentShader)))
                Require(reader.ReadToEnd().Contains("void main"), "shaders come from the exe");
            Require(AssetSource.Files.Except(AssetSource.Editable).All(name => name.StartsWith("Sky/Shaders/")) &&
                AssetSource.Editable.All(AssetSource.Files.Contains), "everything but code can be edited");

            bool missing = false;
            try { AssetSource.Open(folder, builtIn, "Sky/none.txt").Dispose(); }
            catch (FileNotFoundException) { missing = true; }
            Require(missing, "a missing file is reported");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void ProjectEmbedsEveryFile()
    {
        string root = AppFolder();
        XDocument project = XDocument.Load(Path.Combine(root, "VoxelForge.Native.csproj"));
        var embedded = project.Descendants("EmbeddedResource")
            .ToDictionary(item => (string)item.Attribute("LogicalName")!, item => (string)item.Attribute("Include")!);
        foreach (string name in AssetSource.Files)
        {
            Require(embedded.TryGetValue(name, out string? file) && file == name, $"{name} is built into the exe");
            Require(File.Exists(Path.Combine(root, name)), $"{name} exists");
        }
    }

    internal static string AppFolder()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "VoxelForge.Native.csproj"))) return folder.FullName;
        throw new InvalidOperationException("Assets: app folder not found");
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException($"Assets: {what}");
    }
}
