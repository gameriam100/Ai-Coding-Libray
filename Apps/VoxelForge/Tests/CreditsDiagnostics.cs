using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class CreditsDiagnostics
{
    public static void RunAll()
    {
        string root = AssetDiagnostics.AppFolder();
        XDocument project = XDocument.Load(Path.Combine(root, "VoxelForge.Native.csproj"));
        string Property(string name) => project.Descendants(name).Single().Value;

        string version = Property("Version");
        Require(Credits.Contributors.Any(who => who.Versions.Contains(version)),
            $"version {version} has no name in Core/Credits.cs");
        Require(Property("AssemblyVersion") == version + ".0" && Property("FileVersion") == version + ".0" &&
                Property("InformationalVersion").StartsWith($"VoxelForge {version} "), "one version in the project file");
        Require(File.ReadAllText(Path.Combine(root, "UI/Windows/MainWindow.xaml")).Contains($"Title=\"VoxelForge {version}\""),
            "the window title names the version");
        Require(File.ReadLines(Path.Combine(root, "README.md")).Any(line => line.Trim() == $"**Version:** {version}"),
            "the README names the version");

        var listed = Credits.Contributors.SelectMany(who => who.Versions).ToList();
        Require(listed.All(entry => Regex.IsMatch(entry, @"^\d+\.\d+\.\d+$")), "versions look like 1.2.3");
        Require(listed.Count == listed.Distinct().Count(), "a version is listed once");
        Require(Credits.Contributors.Select(who => who.Name).Distinct().Count() == Credits.Contributors.Length, "a name is listed once");
        Require(Credits.Contributors[0] is { Name: "gameriam100", Line: "Creator" }, "the creator comes first");
        Require(Credits.Contributors[1].Line == "1.7.0 \u00B7 1.7.1", "versions read as a list");
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException($"Credits: {what}");
    }
}
