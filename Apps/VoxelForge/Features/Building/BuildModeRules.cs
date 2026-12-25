namespace VoxelForge.Native;

internal enum BuildViewMode
{
    Spectate,
    FirstPerson
}

internal static class BuildViewModeRules
{
    public static bool UsesPlayerMovement(BuildViewMode mode) =>
        mode == BuildViewMode.FirstPerson;

    public static bool UsesCrosshairTarget(BuildViewMode mode, bool menuMouseEdit) =>
        mode == BuildViewMode.FirstPerson && !menuMouseEdit;

    public static bool ShouldEnterFirstPersonFromViewportClick(
        bool pinned, BuildViewMode mode, bool interactiveMenuOpen, bool menuVisible) =>
        !pinned && (interactiveMenuOpen || (mode == BuildViewMode.Spectate && menuVisible));

    public static bool ShouldPreservePinnedSpectateMenu(
        bool pinned, BuildViewMode mode, bool menuVisible) =>
        pinned && mode == BuildViewMode.Spectate && menuVisible;
}

internal static class BuildModeRules
{
    public static bool IsValidEditorMode(string? mode) =>
        mode is "Vanilla" or "Drawing" or "Painting" or "Selection" or "Structures" or "Connected Blocks";

    public static string NormalizeEditorMode(string? mode) =>
        IsValidEditorMode(mode) ? mode! : "Vanilla";

    public static string RestoreEditorMode(
        string? savedEditorMode,
        string? savedBrushMode,
        bool legacySelectionModeEnabled,
        bool legacyConnectedBlocksEnabled = false)
    {
        // Older settings stored selection and connected-block editing as independent
        // toggles. Promote legacy preferences into dedicated editor modes.
        if (legacySelectionModeEnabled) return "Selection";
        if (legacyConnectedBlocksEnabled) return "Connected Blocks";
        if (IsValidEditorMode(savedEditorMode)) return savedEditorMode!;

        return savedBrushMode switch
        {
            "Drawing" => "Drawing",
            "Paint" => "Painting",
            _ => "Vanilla"
        };
    }

    public static string GetBrushMode(string editorMode) =>
        editorMode switch
        {
            "Drawing" => "Drawing",
            "Painting" => "Paint",
            _ => "Vanilla"
        };

    public static bool IsSelectionMode(string editorMode) =>
        string.Equals(editorMode, "Selection", StringComparison.Ordinal);

    public static bool IsConnectedBlocksMode(string? editorMode) =>
        string.Equals(editorMode, "Connected Blocks", StringComparison.Ordinal);

    public static bool UsesRegionSelection(string? editorMode) =>
        editorMode is "Selection" or "Structures";

    public static bool SupportsFirstPersonInput(string? editorMode) =>
        IsValidEditorMode(editorMode);
}
