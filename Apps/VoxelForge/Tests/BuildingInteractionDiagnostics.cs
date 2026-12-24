namespace VoxelForge.Native;

internal static class BuildingInteractionDiagnostics
{
    public static void RunAll()
    {
        VerifySelectionModeRules();
        VerifyFirstPersonBuildModeCoverage();
        VerifyRayBoundaryNormalRules();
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

    private static void VerifyFirstPersonBuildModeCoverage()
    {
        string[] supportedModes =
        [
            "Vanilla", "Drawing", "Painting", "Selection", "Structures", "3D Blocks"
        ];
        foreach (string mode in supportedModes)
        {
            if (!BuildModeRules.SupportsFirstPersonInput(mode))
                throw new InvalidOperationException($"{mode} mode must accept first-person input.");
        }
        if (BuildModeRules.SupportsFirstPersonInput("Unknown"))
            throw new InvalidOperationException("Unknown build modes must not accept first-person edits.");
    }

    private static void VerifyRayBoundaryNormalRules()
    {
        var xDominant = RayBoundaryRules.ResolveNormal(
            crossedX: true, crossedY: true, crossedZ: true,
            new System.Windows.Media.Media3D.Vector3D(0.8, -0.2, 0.6));
        if (xDominant.X != -1 || xDominant.Y != 0 || xDominant.Z != 0)
            throw new InvalidOperationException("An edge hit must select the crossed face most aligned with the ray.");

        var yDominant = RayBoundaryRules.ResolveNormal(
            crossedX: false, crossedY: true, crossedZ: true,
            new System.Windows.Media.Media3D.Vector3D(0.2, -0.9, 0.4));
        if (yDominant.X != 0 || yDominant.Y != 1 || yDominant.Z != 0)
            throw new InvalidOperationException("A dominant downward ray component must select the top face.");

        var sideFace = RayBoundaryRules.ResolveNormal(
            crossedX: true, crossedY: false, crossedZ: false,
            new System.Windows.Media.Media3D.Vector3D(0.1, -0.99, 0.0));
        if (sideFace.X != -1 || sideFace.Y != 0 || sideFace.Z != 0)
            throw new InvalidOperationException("An unambiguous side-face crossing must remain a side face.");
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
