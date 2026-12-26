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

    /// <summary>Panel widths before the UI size scales them.</summary>
    public const double MenuWidth = 400, BlocksWidth = 440, NarrowestPanel = 300;

    /// <summary>One key of the touch pad, and the three in a row with their margins (unscaled).</summary>
    public const double PadKeyWidth = 68, PadWidth = 3 * (PadKeyWidth + 6);

    /// <summary>Screen width the 3D view keeps beside the panels: room for the touch pad and its margins.</summary>
    public static double SmallestView(double uiScale) => Math.Max(250, Math.Ceiling(PadWidth * uiScale) + 28);

    /// <summary>Only one panel when even two narrow ones would squeeze the 3D view away.</summary>
    public static bool OneAtATime(double windowWidth, double uiScale) =>
        windowWidth - 2 * NarrowestPanel * uiScale < SmallestView(uiScale);

    /// <summary>Widths (unscaled) of the open panels; they give up space before the view does.</summary>
    public static (double Menu, double Blocks) PanelWidths(double windowWidth, double uiScale, PanelState state)
    {
        double room = (windowWidth - SmallestView(uiScale)) / uiScale;
        if (state is not { Menu: true, Blocks: true })
            return (Math.Clamp(room, NarrowestPanel, MenuWidth), Math.Clamp(room, NarrowestPanel, BlocksWidth));
        // Both reach the narrowest width at the same moment.
        double give = Math.Clamp((MenuWidth + BlocksWidth - room) / (MenuWidth + BlocksWidth - 2 * NarrowestPanel), 0, 1);
        return (Math.Floor(MenuWidth - (MenuWidth - NarrowestPanel) * give),
            Math.Floor(BlocksWidth - (BlocksWidth - NarrowestPanel) * give));
    }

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
