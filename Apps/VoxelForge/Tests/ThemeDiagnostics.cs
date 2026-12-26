using System.Text.RegularExpressions;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class ThemeDiagnostics
{
    public static void RunAll()
    {
        Readable();
        SameKeys();
        XamlUsesThemeKeys();
    }

    private static void Readable()
    {
        Require(Math.Abs(ThemePalette.Contrast(0xFF000000, 0xFFFFFFFF) - 21) < 0.01, "black on white is 21:1");
        foreach (string theme in new[] { ThemePalette.Dark, ThemePalette.Light })
        {
            var colors = ThemePalette.Colors(theme);
            foreach ((string text, string back) in ThemePalette.TextPairs)
            {
                double ratio = ThemePalette.Contrast(colors[text], colors[back]);
                Require(ratio >= 4.5, $"{theme}: {text} on {back} is {ratio:0.00}:1");
            }
        }
    }

    private static void SameKeys()
    {
        Require(ThemePalette.Colors(ThemePalette.Dark).Keys.Order().SequenceEqual(
            ThemePalette.Colors(ThemePalette.Light).Keys.Order()), "both themes name the same colours");
        Require(ThemePalette.Normalize("light") == "Dark" && ThemePalette.Normalize(null) == "Dark" &&
                ThemePalette.Normalize("Light") == "Light", "unknown names are dark");
    }

    /// <summary>A brush taken with StaticResource, or written as a colour, would not change with the theme.</summary>
    private static void XamlUsesThemeKeys()
    {
        var keys = ThemePalette.Colors(ThemePalette.Dark).Keys.ToHashSet();
        string root = AssetDiagnostics.AppFolder();
        foreach (string file in new[] { "App/App.xaml", "UI/Windows/MainWindow.xaml" })
        {
            string xaml = File.ReadAllText(Path.Combine(root, file));
            foreach (Match use in Regex.Matches(xaml, @"\{(Static|Dynamic)Resource (\w+)\}"))
                if (keys.Contains(use.Groups[2].Value))
                    Require(use.Groups[1].Value == "Dynamic", $"{file}: {use.Value}");
            foreach (string line in xaml.Split('\n'))
            {
                // Two elements show a chosen block or colour; everything else follows the theme.
                if (line.Contains("x:Name=\"SelectedBlockPreview\"") || line.Contains("x:Name=\"ColorSelectionPreview\"")) continue;
                Require(!Regex.IsMatch(line, "(Background|Foreground|BorderBrush|Fill|Stroke|CaretBrush)(\" Value)?=\"(#|White\"|Black\")"),
                    $"{file}: fixed colour in {line.Trim()}");
            }
        }
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException($"Theme: {what}");
    }
}
