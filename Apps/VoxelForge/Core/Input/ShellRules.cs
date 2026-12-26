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

    public static PanelState Open(PanelState state, bool menu, bool narrow) => menu
        ? new PanelState(true, state.Blocks && !narrow)
        : new PanelState(state.Menu && !narrow, true);

    public static PanelState Toggle(PanelState state, bool menu, bool narrow) =>
        (menu ? state.Menu : state.Blocks)
            ? menu ? state with { Menu = false } : state with { Blocks = false }
            : Open(state, menu, narrow);
}
