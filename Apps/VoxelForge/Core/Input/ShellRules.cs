namespace VoxelForge.Native;

internal readonly record struct PanelState(bool Menu, bool Blocks);

/// <summary>Layout decisions of the editor shell, free of WPF.</summary>
internal static class ShellRules
{
    public const double NarrowWidth = 1100;
    public static readonly PanelState WideDefault = new(Menu: false, Blocks: true);

    /// <summary>"Auto" (empty) is L on a touch screen, else M.</summary>
    public static string NormalizeUiSize(string? size) => size is "S" or "M" or "L" or "XL" ? size : "";

    public static double UiScale(string? size, bool touchDigitizer) => NormalizeUiSize(size) switch
    {
        "S" => 0.85,
        "M" => 1.0,
        "L" => 1.15,
        "XL" => 1.3,
        _ => touchDigitizer ? 1.15 : 1.0
    };

    /// <summary>Width in unscaled units decides: a bigger UI needs a bigger window.</summary>
    public static bool IsNarrow(double windowWidth, double uiScale) => windowWidth / uiScale < NarrowWidth;

    /// <summary>Both panels close when the window turns narrow and return when it turns wide.</summary>
    public static PanelState Resize(PanelState state, bool wasNarrow, bool narrow) =>
        wasNarrow == narrow ? state : narrow ? default : WideDefault;

    public const double MenuWidth = 400, BlocksWidth = 440;

    /// <summary>Only one panel at a time when both would leave the 3D view under 45 % of the window.</summary>
    public static bool OneAtATime(double windowWidth, double uiScale) => IsNarrow(windowWidth, uiScale) ||
        windowWidth - (MenuWidth + BlocksWidth) * uiScale < windowWidth * 0.45;

    public static PanelState Open(PanelState state, bool menu, bool single) => menu
        ? new PanelState(true, state.Blocks && !single)
        : new PanelState(state.Menu && !single, true);

    /// <summary>A page that acts on world clicks must not stay active behind a closed menu.</summary>
    public static string VisiblePage(string page, bool menuOpen) =>
        page == "attributes" && !menuOpen ? "menu" : page;

    public static PanelState Toggle(PanelState state, bool menu, bool single) =>
        (menu ? state.Menu : state.Blocks)
            ? menu ? state with { Menu = false } : state with { Blocks = false }
            : Open(state, menu, single);
}
