namespace VoxelForge.Native;

/// <summary>
/// The two colour sets of the editor (0xAARRGGBB), free of WPF. Every key becomes a brush
/// resource of the same name; XAML and code reach it through DynamicResource.
/// </summary>
internal static class ThemePalette
{
    public const string Dark = "Dark", Light = "Light";

    public static string Normalize(string? theme) => theme == Light ? Light : Dark;

    public static IReadOnlyDictionary<string, uint> Colors(string? theme) =>
        Normalize(theme) == Light ? LightColors : DarkColors;

    private static readonly Dictionary<string, uint> DarkColors = new()
    {
        ["Bg"] = 0xFF10141B, ["Panel"] = 0xFF181E28, ["Surface"] = 0xFF252D3B, ["Hover"] = 0xFF313B4D,
        ["Edge"] = 0xFF465369, ["Text"] = 0xFFF1F5F9, ["Muted"] = 0xFFB9C4D6, ["Accent"] = 0xFF2563EB,
        ["AccentText"] = 0xFF8CB8FF, ["Danger"] = 0xFFA61E1E,
        ["OnAccent"] = 0xFFFFFFFF,      // text on Accent and Danger
        ["Ring"] = 0xFFFFFFFF,          // outline of the selected button
        ["Shade"] = 0xFFFFFFFF,         // hover and press wash over a button
        ["OverlayBack"] = 0xC810141B,   // labels floating over the 3D view
        ["OverlayText"] = 0xFFFFFFFF,
        ["OverlayButton"] = 0xD7252D3B, // touch pad
        ["HudBack"] = 0xBE0F172A,       // hotbar
        ["HudEdge"] = 0xFF808080,
        ["HudSelected"] = 0xFFFFD700,
        ["CanvasBack"] = 0xFFE1E7EE,    // behind the texture being painted
        ["CanvasEdge"] = 0xFF94A3B8
    };

    private static readonly Dictionary<string, uint> LightColors = new()
    {
        ["Bg"] = 0xFFF4F6FA, ["Panel"] = 0xFFE6EAF2, ["Surface"] = 0xFFFFFFFF, ["Hover"] = 0xFFD3DCEA,
        ["Edge"] = 0xFF8592A9, ["Text"] = 0xFF111827, ["Muted"] = 0xFF3F4B5F, ["Accent"] = 0xFF1D4ED8,
        ["AccentText"] = 0xFF1E40AF, ["Danger"] = 0xFFB42323,
        ["OnAccent"] = 0xFFFFFFFF,
        ["Ring"] = 0xFF0B1220,
        ["Shade"] = 0xFF000000,
        ["OverlayBack"] = 0xE6F4F6FA,
        ["OverlayText"] = 0xFF111827,
        ["OverlayButton"] = 0xE6FFFFFF,
        ["HudBack"] = 0xD9F4F6FA,
        ["HudEdge"] = 0xFF6B7280,
        ["HudSelected"] = 0xFFB45309,
        ["CanvasBack"] = 0xFFE1E7EE,
        ["CanvasEdge"] = 0xFF64748B
    };

    /// <summary>Every place text or a digit is drawn on a colour of the theme.</summary>
    public static readonly (string Text, string Back)[] TextPairs =
    [
        ("Text", "Bg"), ("Text", "Panel"), ("Text", "Surface"), ("Text", "Hover"),
        ("Muted", "Bg"), ("Muted", "Panel"), ("Muted", "Surface"), ("Muted", "Hover"),
        ("AccentText", "Bg"), ("AccentText", "Panel"), ("AccentText", "Surface"),
        ("OnAccent", "Accent"), ("OnAccent", "Danger"),
        ("OverlayText", "OverlayBack"), ("OverlayText", "HudBack"), ("Text", "OverlayButton")
    ];

    /// <summary>
    /// WCAG contrast of text on a background. A see-through background lies over the 3D view,
    /// which can be anything, so the worse of black and white behind it counts.
    /// </summary>
    public static double Contrast(uint text, uint back)
    {
        double worst = double.MaxValue;
        foreach (uint behind in (back >> 24) == 0xFF ? [back] : new[] { 0xFF000000u, 0xFFFFFFFFu })
        {
            uint surface = Over(back, behind);
            double a = Luminance(Over(text, surface)), b = Luminance(surface);
            worst = Math.Min(worst, (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05));
        }
        return worst;
    }

    private static uint Over(uint top, uint under)
    {
        double alpha = (top >> 24) / 255.0;
        uint Mix(int shift) => (uint)Math.Round(((top >> shift) & 0xFF) * alpha + ((under >> shift) & 0xFF) * (1 - alpha)) << shift;
        return 0xFF000000u | Mix(16) | Mix(8) | Mix(0);
    }

    private static double Luminance(uint color)
    {
        static double Linear(uint channel)
        {
            double value = channel / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear((color >> 16) & 0xFF) + 0.7152 * Linear((color >> 8) & 0xFF) + 0.0722 * Linear(color & 0xFF);
    }
}
