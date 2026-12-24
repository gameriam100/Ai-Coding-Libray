namespace VoxelForge.Native;

internal static class BuildingInteractionDiagnostics
{
    public static void RunAll()
    {
        VerifySelectionModeRules();
        VerifyFirstPersonHoldRepeatRules();

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, true, false))
            throw new InvalidOperationException("Connected-block editing must not intercept the empty floor.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, false, false))
            throw new InvalidOperationException("Connected-block editing must not intercept an unoccupied cell.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, true, false, true))
            throw new InvalidOperationException("Connected-block editing must not override small-block editing.");

        if (!BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, false, true))
            throw new InvalidOperationException("An occupied full-size voxel should activate connected-block editing.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(false, false, false, true))
            throw new InvalidOperationException("Connected-block editing must remain disabled when the tool is off.");
    }

    private static void VerifyFirstPersonHoldRepeatRules()
    {
        foreach (bool interactive in new[] { false, true })
        foreach (bool menuOpen in new[] { false, true })
        foreach (bool smallBlocks in new[] { false, true })
        foreach (string brushMode in new[] { "Vanilla", "Paint", "Drawing" })
        foreach (bool selection in new[] { false, true })
        {
            if (FirstPersonActionRules.UsesHoldRepeat(
                interactive, menuOpen, smallBlocks, brushMode, selection))
                throw new InvalidOperationException(
                    "Build input must extend a drag stroke and commit once on release, never use periodic hold-repeat.");
        }
    }

    private static void VerifySelectionModeRules()
    {
        if (!BuildModeRules.IsValidEditorMode("Selection"))
            throw new InvalidOperationException("Selection must be a supported editor mode.");
        if (BuildModeRules.NormalizeEditorMode("Selection") != "Selection")
            throw new InvalidOperationException("Selection mode must survive editor-mode normalization.");
        if (!BuildModeRules.UsesRegionSelection("Selection") ||
            !BuildModeRules.UsesRegionSelection("Structures"))
            throw new InvalidOperationException("Selection and Structures modes must both support first-person region picking.");
        if (BuildModeRules.UsesRegionSelection("Vanilla"))
            throw new InvalidOperationException("Regular brush modes must not intercept pointer input as region selection.");
        if (BuildModeRules.GetBrushMode("Selection") != "Vanilla")
            throw new InvalidOperationException("Selection mode must not inherit a drawing or painting brush.");
        if (BuildModeRules.RestoreEditorMode("Painting", "Paint", legacySelectionModeEnabled: true) != "Selection")
            throw new InvalidOperationException("Legacy selection-tool settings must migrate to the dedicated Selection mode.");
        if (BuildModeRules.RestoreEditorMode("Selection", "Drawing", legacySelectionModeEnabled: false) != "Selection")
            throw new InvalidOperationException("The saved Selection editor mode must be restored.");
        if (BuildModeRules.RestoreEditorMode("Unknown", "Drawing", legacySelectionModeEnabled: false) != "Drawing")
            throw new InvalidOperationException("Unsupported saved modes must retain the legacy brush-mode fallback.");
    }
}
