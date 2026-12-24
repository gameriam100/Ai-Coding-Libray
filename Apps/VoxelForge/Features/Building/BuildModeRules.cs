namespace VoxelForge.Native;

internal static class BuildModeRules
{
    public static bool IsValidEditorMode(string? mode) =>
        mode is "Vanilla" or "Drawing" or "Painting" or "Selection" or "Structures" or "3D Blocks";

    public static string NormalizeEditorMode(string? mode) =>
        IsValidEditorMode(mode) ? mode! : "Vanilla";

    public static string RestoreEditorMode(
        string? savedEditorMode,
        string? savedBrushMode,
        bool legacySelectionModeEnabled)
    {
        // Older settings stored selection as an independent checkbox. Migrate that
        // preference to the dedicated Selection editor mode.
        if (legacySelectionModeEnabled) return "Selection";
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

    public static bool UsesRegionSelection(string? editorMode) =>
        editorMode is "Selection" or "Structures";

    public static bool SupportsFirstPersonInput(string? editorMode) =>
        IsValidEditorMode(editorMode);
}
