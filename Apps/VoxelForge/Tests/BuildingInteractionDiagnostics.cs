namespace VoxelForge.Native;

internal static class BuildingInteractionDiagnostics
{
    public static void RunAll()
    {
        VerifySelectionModeRules();
        VerifyBuildViewModeSeparation();
        VerifyPinnedSpectateMenuRules();
        VerifyNoStandaloneThreeDBlocksMode();
        VerifyConnectedPreviewRequestReuse();
        VerifyDrawingPlanePreviewRules();
        VerifyFirstPersonBuildModeCoverage();
        VerifyConnectedBlocksModeMigration();
        VerifyRayBoundaryNormalRules();
        VerifyPlacementFaceResolution();
        VerifyHierarchicalRaySkipRules();
        VerifyMicroHierarchyParentGuard();
        VerifyCustomShapeSurfaceTraversal();
        VerifyFirstPersonPointerSourceRouting();
        VerifyFirstPersonHoldRepeatRules();

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, true, false))
            throw new InvalidOperationException("Connected-block editing must not intercept the empty floor.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, false))
            throw new InvalidOperationException("Connected-block editing must not intercept an unoccupied cell.");

        if (!BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, true))
            throw new InvalidOperationException("A connected-block mode must act on occupied full-size voxels, even when the legacy small-block preference is enabled.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(false, false, true))
            throw new InvalidOperationException("Connected-block editing must remain disabled when the tool is off.");
    }

    private static void VerifyBuildViewModeSeparation()
    {
        if (BuildViewModeRules.UsesPlayerMovement(BuildViewMode.Spectate))
            throw new InvalidOperationException("Spectate must keep the editor camera and must not start player movement.");

        if (!BuildViewModeRules.UsesPlayerMovement(BuildViewMode.FirstPerson))
            throw new InvalidOperationException("First-Person must use player movement and the moving camera.");

        if (BuildViewModeRules.UsesCrosshairTarget(BuildViewMode.Spectate, menuMouseEdit: false))
            throw new InvalidOperationException("Spectate building must target the viewport pointer, not the crosshair.");

        if (!BuildViewModeRules.UsesCrosshairTarget(BuildViewMode.FirstPerson, menuMouseEdit: false))
            throw new InvalidOperationException("First-Person building must target the centered crosshair.");

        if (BuildViewModeRules.UsesCrosshairTarget(BuildViewMode.FirstPerson, menuMouseEdit: true))
            throw new InvalidOperationException("First-Person menu edits must use the visible menu/viewport pointer.");

        // The view mode is intentionally independent of the editor tool mode.
        foreach (string tool in new[] { "Vanilla", "Drawing", "Painting", "Connected Blocks", "Selection", "Structures" })
        {
            if (!BuildModeRules.IsValidEditorMode(tool))
                throw new InvalidOperationException($"{tool} must remain a shared editor tool in both view modes.");
        }
    }

    private static void VerifyPinnedSpectateMenuRules()
    {
        if (!BuildViewModeRules.ShouldPreservePinnedSpectateMenu(
                true, BuildViewMode.Spectate, true))
            throw new InvalidOperationException("A pinned Spectate menu must remain visible during viewport build input.");

        if (BuildViewModeRules.ShouldPreservePinnedSpectateMenu(
                false, BuildViewMode.Spectate, true) ||
            BuildViewModeRules.ShouldPreservePinnedSpectateMenu(
                true, BuildViewMode.FirstPerson, true) ||
            BuildViewModeRules.ShouldPreservePinnedSpectateMenu(
                true, BuildViewMode.Spectate, false))
            throw new InvalidOperationException("Pinned-menu preservation must be limited to a visible pinned Spectate menu.");

        if (BuildViewModeRules.ShouldEnterFirstPersonFromViewportClick(
                true, BuildViewMode.Spectate, false, true))
            throw new InvalidOperationException("A pinned Spectate viewport click must not switch to First-Person.");

        if (!BuildViewModeRules.ShouldEnterFirstPersonFromViewportClick(
                false, BuildViewMode.Spectate, false, true) ||
            !BuildViewModeRules.ShouldEnterFirstPersonFromViewportClick(
                false, BuildViewMode.FirstPerson, true, true))
            throw new InvalidOperationException("Unpinned menu viewport clicks must retain their intended First-Person transition.");
    }

    private static void VerifyNoStandaloneThreeDBlocksMode()
    {
        if (BuildModeRules.IsValidEditorMode("3D Blocks") ||
            BuildModeRules.NormalizeEditorMode("3D Blocks") != "Vanilla" ||
            BuildModeRules.RestoreEditorMode("3D Blocks", "Vanilla", false) != "Vanilla")
            throw new InvalidOperationException("Legacy 3D Blocks editor-mode settings must migrate to Vanilla.");

        foreach (string mode in new[] { "Vanilla", "Drawing", "Painting", "Selection", "Structures", "Connected Blocks" })
        {
            if (!BuildModeRules.IsValidEditorMode(mode))
                throw new InvalidOperationException($"{mode} must remain an available Build mode.");
        }
    }

    private static void VerifyConnectedPreviewRequestReuse()
    {
        if (!BuildInteractionRules.ShouldReuseConnectedPreviewRequest(
                12, 12, "stone", "stone"))
            throw new InvalidOperationException("Hovering another block of the same type must reuse the in-flight connected scan.");

        if (BuildInteractionRules.ShouldReuseConnectedPreviewRequest(
                11, 12, "stone", "stone") ||
            BuildInteractionRules.ShouldReuseConnectedPreviewRequest(
                12, 12, "stone", "dirt") ||
            BuildInteractionRules.ShouldReuseConnectedPreviewRequest(
                12, 12, null, "stone"))
            throw new InvalidOperationException("Connected preview scans must not be reused across world revisions or block types.");
    }

    private static void VerifyDrawingPlanePreviewRules()
    {
        if (!BuildInteractionRules.ShouldUseDrawingPlanePreview(
                drawingMode: true, smallBlocksMode: false, drawingPlaneActive: true))
            throw new InvalidOperationException("An active full-block Drawing plane must drive previews without requiring a world hit.");

        if (BuildInteractionRules.ShouldUseDrawingPlanePreview(
                drawingMode: false, smallBlocksMode: false, drawingPlaneActive: true) ||
            BuildInteractionRules.ShouldUseDrawingPlanePreview(
                drawingMode: true, smallBlocksMode: true, drawingPlaneActive: true) ||
            BuildInteractionRules.ShouldUseDrawingPlanePreview(
                drawingMode: true, smallBlocksMode: false, drawingPlaneActive: false))
            throw new InvalidOperationException("Drawing-plane previews must be limited to Drawing mode with an active plane and full-size blocks.");

        if (!BuildInteractionRules.TryResolveDrawingPlane(
                "Floor", 3, 7, -2, 0, 1, 0, 0, -1, out string floorAxis, out double floorPlane) ||
            floorAxis != "y" || floorPlane != 8.0)
            throw new InvalidOperationException("Floor Drawing must target the adjacent cell above the support block.");

        if (!BuildInteractionRules.TryResolveDrawingPlane(
                "Wall", 3, 7, -2, 1, 0, 0, 0, -1, out string positiveXAxis, out double positiveXPlane) ||
            positiveXAxis != "x" || positiveXPlane != 4.0)
            throw new InvalidOperationException("Positive X wall Drawing must target the adjacent cell outside the support block.");

        if (!BuildInteractionRules.TryResolveDrawingPlane(
                "Wall", 3, 7, -2, -1, 0, 0, 0, 1, out string negativeXAxis, out double negativeXPlane) ||
            negativeXAxis != "x" || !(negativeXPlane < 3.0 && Math.Floor(negativeXPlane) == 2.0))
            throw new InvalidOperationException("Negative X wall Drawing must target the adjacent cell outside the support block.");

        if (!BuildInteractionRules.TryResolveDrawingPlane(
                "Wall", 3, 7, -2, 0, 0, 1, -1, 0, out string positiveZAxis, out double positiveZPlane) ||
            positiveZAxis != "z" || positiveZPlane != -1.0)
            throw new InvalidOperationException("Positive Z wall Drawing must target the adjacent cell outside the support block.");

        if (!BuildInteractionRules.TryResolveDrawingPlane(
                "Wall", 3, 7, -2, 0, 0, -1, 1, 0, out string negativeZAxis, out double negativeZSidePlane) ||
            negativeZAxis != "z" || !(negativeZSidePlane < -2.0 && Math.Floor(negativeZSidePlane) == -3.0))
            throw new InvalidOperationException("Negative Z wall Drawing must target the adjacent cell outside the support block.");

        if (!BuildInteractionRules.TryResolveDrawingCell(
                0, 0, 0, 1, 1, 2, "x", 1.5, out var xPlane) ||
            xPlane != (1, 1, 3))
            throw new InvalidOperationException("X-plane drawing targets must use the ray-plane intersection and floor cell coordinates.");

        if (!BuildInteractionRules.TryResolveDrawingCell(
                0, 0, 0, 1, -1, 0, "y", -1.5, out var negativeYPlane) ||
            negativeYPlane != (1, -2, 0))
            throw new InvalidOperationException("Negative Y-plane drawing coordinates must floor toward negative infinity.");

        if (!BuildInteractionRules.TryResolveDrawingCell(
                0, 0, 0, 0, 0, -1, "z", -1.5, out var negativeZPlane) ||
            negativeZPlane != (0, 0, -2))
            throw new InvalidOperationException("Negative Z-plane drawing coordinates must preserve the selected plane cell.");

        if (BuildInteractionRules.TryResolveDrawingCell(
                0, 0, 0, 0, 1, 1, "x", 1.0, out _) ||
            BuildInteractionRules.TryResolveDrawingCell(
                0, 0, 0, 1, 1, 1, "x", -1.0, out _) ||
            BuildInteractionRules.TryResolveDrawingCell(
                0, 0, 0, 1, 1, 1, "invalid", 1.0, out _))
            throw new InvalidOperationException("Parallel, behind-camera, and invalid-axis drawing plane intersections must be rejected.");
    }

    private static void VerifyFirstPersonBuildModeCoverage()
    {
        string[] supportedModes =
        [
            "Vanilla", "Drawing", "Painting", "Connected Blocks", "Selection", "Structures"
        ];
        foreach (string mode in supportedModes)
        {
            if (!BuildModeRules.SupportsFirstPersonInput(mode))
                throw new InvalidOperationException($"{mode} mode must accept first-person input.");
        }
        if (BuildModeRules.SupportsFirstPersonInput("Unknown"))
            throw new InvalidOperationException("Unknown build modes must not accept first-person edits.");
    }

    private static void VerifyConnectedBlocksModeMigration()
    {
        if (!BuildModeRules.IsValidEditorMode("Connected Blocks") ||
            !BuildModeRules.IsConnectedBlocksMode("Connected Blocks"))
            throw new InvalidOperationException("Connected Blocks must be a supported dedicated editor mode.");
        if (BuildModeRules.RestoreEditorMode("Vanilla", "Vanilla", false, legacyConnectedBlocksEnabled: true) != "Connected Blocks")
            throw new InvalidOperationException("Legacy connected-block preference must migrate to the dedicated mode.");
        if (BuildModeRules.RestoreEditorMode("Selection", "Vanilla", true, legacyConnectedBlocksEnabled: true) != "Selection")
            throw new InvalidOperationException("Selection mode must retain priority over legacy connected-block settings.");
        if (BuildModeRules.GetBrushMode("Connected Blocks") != "Vanilla")
            throw new InvalidOperationException("Connected Blocks mode must use standard full-size block operations.");
        if (BuildModeRules.UsesRegionSelection("Connected Blocks"))
            throw new InvalidOperationException("Connected Blocks must not route input through region selection.");
    }

    private static void VerifyPlacementFaceResolution()
    {
        static void Expect(
            (int X, int Y, int Z) expected,
            (int X, int Y, int Z) actual,
            string scenario)
        {
            if (actual != expected)
                throw new InvalidOperationException(
                    $"Placement face resolution failed for {scenario}: expected {expected}, got {actual}.");
        }

        Expect((5, 7, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, 1, 0, 0, false),
            "positive X face");
        Expect((3, 7, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, -1, 0, 0, false),
            "negative X face");
        Expect((4, 8, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, 0, 1, 0, false),
            "positive Y face");
        Expect((4, 6, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, 0, -1, 0, false),
            "negative Y face");
        Expect((4, 7, -1),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, 0, 0, 1, false),
            "positive Z face");
        Expect((4, 7, -3),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, 0, 0, -1, false),
            "negative Z face");

        // Empty floor is the support plane itself, not a neighboring side cell.
        Expect((4, 0, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 0, -2, 0, 1, 0, true),
            "floor hit");

        // At edges/corners, retain the existing deterministic dominant-axis
        // resolution so preview and click-to-place choose the same target.
        Expect((5, 7, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, 0.8, 0.8, 0.1, false),
            "X/Y edge tie");
        Expect((4, 8, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, 0.1, 0.8, 0.8, false),
            "Y/Z edge tie");
        Expect((3, 7, -2),
            BuildInteractionRules.ResolveAdjacentCell(4, 7, -2, -0.9, 0.6, 0.1, false),
            "dominant negative X corner");

        // Signed coordinates remain floor-consistent on both sides of zero.
        Expect((-9, -4, 6),
            BuildInteractionRules.ResolveAdjacentCell(-8, -4, 6, -1, 0, 0, false),
            "negative world coordinate");
    }

    private static void VerifyRayBoundaryNormalRules()
    {
        var xDominant = BuildInteractionRules.ResolveRayBoundaryNormal(
            true, true, true, 0.8, -0.2, 0.6);
        if (xDominant.X != -1 || xDominant.Y != 0 || xDominant.Z != 0)
            throw new InvalidOperationException("An edge hit must select the crossed face most aligned with the ray.");

        var yDominant = BuildInteractionRules.ResolveRayBoundaryNormal(
            false, true, true, 0.2, -0.9, 0.4);
        if (yDominant.X != 0 || yDominant.Y != 1 || yDominant.Z != 0)
            throw new InvalidOperationException("A dominant downward ray component must select the top face.");

        var sideFace = BuildInteractionRules.ResolveRayBoundaryNormal(
            true, false, false, 0.1, -0.99, 0.0);
        if (sideFace.X != -1 || sideFace.Y != 0 || sideFace.Z != 0)
            throw new InvalidOperationException("An unambiguous side-face crossing must remain a side face.");
    }

    private static void VerifyHierarchicalRaySkipRules()
    {
        static bool Skip(
            int stepCells,
            double originX, double originY, double originZ,
            double directionX, double directionY, double directionZ,
            ref int x, ref int y, ref int z,
            int stepX, int stepY, int stepZ,
            ref double maxX, ref double maxY, ref double maxZ,
            ref double currentT, double exit,
            out (int X, int Y, int Z) normal) =>
            HierarchicalRayTraversal.TrySkipEmptyCell(
                stepCells,
                originX, originY, originZ,
                directionX, directionY, directionZ,
                ref x, ref y, ref z,
                stepX, stepY, stepZ,
                ref maxX, ref maxY, ref maxZ,
                exit, exit, ref currentT, out normal);

        int x = -9, y = 0, z = 0;
        double maxX = 0.5, maxY = double.PositiveInfinity, maxZ = double.PositiveInfinity;
        double currentT = 0;
        if (!Skip(8, -8.5, 0.5, 0.5, 1, 0, 0,
            ref x, ref y, ref z, 1, 0, 0,
            ref maxX, ref maxY, ref maxZ, ref currentT, 4,
            out var normal) ||
            x != -8 || y != 0 || z != 0 ||
            Math.Abs(currentT - 0.5) > 1e-8 ||
            normal != (-1, 0, 0))
            throw new InvalidOperationException(
                "Positive-ray 8³ skipping must floor-align a negative group and enter the next cell at its exact boundary.");

        x = -8; y = 0; z = 0;
        maxX = 0.5; maxY = double.PositiveInfinity; maxZ = double.PositiveInfinity;
        currentT = 0;
        if (!Skip(8, -7.5, 0.5, 0.5, -1, 0, 0,
            ref x, ref y, ref z, -1, 0, 0,
            ref maxX, ref maxY, ref maxZ, ref currentT, 4,
            out normal) ||
            x != -9 || Math.Abs(currentT - 0.5) > 1e-8 ||
            normal != (1, 0, 0))
            throw new InvalidOperationException(
                "Negative-ray 8³ skipping must cross from the signed -8 group into the preceding group without a gap.");

        x = -3; y = 0; z = 0;
        maxX = 0.5; maxY = double.PositiveInfinity; maxZ = double.PositiveInfinity;
        currentT = 0;
        if (!Skip(2, -2.5, 0.5, 0.5, 1, 0, 0,
            ref x, ref y, ref z, 1, 0, 0,
            ref maxX, ref maxY, ref maxZ, ref currentT, 4,
            out normal) ||
            x != -2 || Math.Abs(currentT - 0.5) > 1e-8 ||
            normal != (-1, 0, 0))
            throw new InvalidOperationException(
                "Positive-ray 2³ skipping must align the smallest hierarchy group at negative coordinates.");

        x = -2; y = 0; z = 0;
        maxX = 0.5; maxY = double.PositiveInfinity; maxZ = double.PositiveInfinity;
        currentT = 0;
        if (!Skip(2, -1.5, 0.5, 0.5, -1, 0, 0,
            ref x, ref y, ref z, -1, 0, 0,
            ref maxX, ref maxY, ref maxZ, ref currentT, 4,
            out normal) ||
            x != -3 || Math.Abs(currentT - 0.5) > 1e-8 ||
            normal != (1, 0, 0))
            throw new InvalidOperationException(
                "Negative-ray 2³ skipping must cross the signed group boundary without leaving a gap.");

        double diagonal = 1.0 / Math.Sqrt(2.0);
        x = -9; y = 0; z = -9;
        maxX = 0.5 / diagonal; maxY = double.PositiveInfinity; maxZ = 0.5 / diagonal;
        currentT = 0;
        if (!Skip(8, -8.5, 0.5, -8.5, diagonal, 0, diagonal,
            ref x, ref y, ref z, 1, 0, 1,
            ref maxX, ref maxY, ref maxZ, ref currentT, 4,
            out normal) ||
            x != -8 || z != -8 ||
            Math.Abs(currentT - (0.5 / diagonal)) > 1e-8 ||
            normal != (-1, 0, 0))
            throw new InvalidOperationException(
                "A simultaneous negative-coordinate edge/corner skip must advance all crossed axes and choose a deterministic normal.");

        x = -9; y = 0; z = 0;
        maxX = 0.5; maxY = double.PositiveInfinity; maxZ = double.PositiveInfinity;
        currentT = 0;
        if (HierarchicalRayTraversal.TrySkipEmptyCell(
            8, -8.5, 0.5, 0.5, 1, 0, 0,
            ref x, ref y, ref z, 1, 0, 0,
            ref maxX, ref maxY, ref maxZ,
            exit: 0.49, traceReach: 4, ref currentT, out normal) ||
            x != -9 || Math.Abs(currentT) > 1e-12 ||
            normal != (0, 0, 0))
            throw new InvalidOperationException(
                "Hierarchical skipping must not cross a group boundary beyond the ray segment exit.");

        x = -9; y = 0; z = 0;
        maxX = 0.5; maxY = double.PositiveInfinity; maxZ = double.PositiveInfinity;
        currentT = 0;
        if (HierarchicalRayTraversal.TrySkipEmptyCell(
            8, -8.5, 0.5, 0.5, 1, 0, 0,
            ref x, ref y, ref z, 1, 0, 0,
            ref maxX, ref maxY, ref maxZ,
            exit: 4, traceReach: 0.49, ref currentT, out normal) ||
            x != -9 || Math.Abs(currentT) > 1e-12 ||
            normal != (0, 0, 0))
            throw new InvalidOperationException(
                "Hierarchical skipping must respect the configured ray trace reach as well as the segment exit.");

        x = -64; y = 0; z = 0;
        maxX = 63.5; maxY = double.PositiveInfinity; maxZ = double.PositiveInfinity;
        currentT = 0;
        if (!Skip(64, -63.5, 0.5, 0.5, 1, 0, 0,
            ref x, ref y, ref z, 1, 0, 0,
            ref maxX, ref maxY, ref maxZ, ref currentT, 100,
            out normal) ||
            x != 0 || Math.Abs(currentT - 63.5) > 1e-8 ||
            normal != (-1, 0, 0))
            throw new InvalidOperationException(
                "Positive-ray 64³ skipping must exit the negative region exactly at x=0.");

        x = 0; y = 0; z = 0;
        maxX = 0.5; maxY = double.PositiveInfinity; maxZ = double.PositiveInfinity;
        currentT = 0;
        if (!Skip(64, 0.5, 0.5, 0.5, -1, 0, 0,
            ref x, ref y, ref z, -1, 0, 0,
            ref maxX, ref maxY, ref maxZ, ref currentT, 4,
            out normal) ||
            x != -1 || Math.Abs(currentT - 0.5) > 1e-8 ||
            normal != (1, 0, 0))
            throw new InvalidOperationException(
                "Negative-ray 64³ skipping must cross from region zero into the negative region at x=0.");
    }

    private static void VerifyMicroHierarchyParentGuard()
    {
        var world = new HierarchicalVoxelWorldStore((_, _, _) => { });

        foreach (int step in new[] { 2, 8, 64 })
        {
            if (!HierarchicalRayTraversal.IsWholeBlockParentGroupEmpty(
                world, -9, 0, -9, step))
                throw new InvalidOperationException(
                    $"An empty signed microvoxel {step}³ group must have no whole-block parent cells.");

            int groupMinX = -9 & ~(step - 1);
            int groupMinY = 0;
            int groupMinZ = -9 & ~(step - 1);
            int parentX = groupMinX >> 4;
            int parentY = groupMinY >> 4;
            int parentZ = groupMinZ >> 4;
            world.SetVoxel(VoxelResolution.WholeBlock, parentX, parentY, parentZ, 31);
            if (HierarchicalRayTraversal.IsWholeBlockParentGroupEmpty(
                world, -9, 0, -9, step))
                throw new InvalidOperationException(
                    $"A whole-block parent inside a signed microvoxel {step}³ group must prevent skipping.");
            world.SetVoxel(VoxelResolution.WholeBlock, parentX, parentY, parentZ, 0);
        }

        world.SetVoxel(VoxelResolution.WholeBlock, -1, 0, -1, 47);
        if (HierarchicalRayTraversal.IsWholeBlockParentGroupEmpty(world, -9, 0, -9, 8))
            throw new InvalidOperationException(
                "The micro-to-parent range conversion must include the parent block at negative coordinates.");
        if (HierarchicalRayTraversal.IsWholeBlockParentGroupEmpty(world, -40, 0, -40, 64))
            throw new InvalidOperationException(
                "A broad 64³ micro group must see an occupied parent anywhere inside its full bounds.");
        if (!HierarchicalRayTraversal.IsWholeBlockParentGroupEmpty(world, -40, 0, -40, 8))
            throw new InvalidOperationException(
                "An 8³ sub-group of an empty 64³ micro region must remain skippable when its neighboring parent block is occupied elsewhere in the broad region.");
        if (!HierarchicalRayTraversal.IsWholeBlockParentGroupEmpty(world, 9, 0, 9, 8))
            throw new InvalidOperationException(
                "A separate positive-coordinate microvoxel group must remain skippable.");
    }

    private static void VerifyCustomShapeSurfaceTraversal()
    {
        var occupancy = new bool[RayVoxelShape.VoxelCount];
        occupancy[8 + 16 * (8 + 16 * 8)] = true;

        // Ray travels through a cut-out and reaches the one occupied fine voxel
        // in a parent block at negative X/Z coordinates.
        if (!CustomShapeRayTraversal.TryHitOccupiedVoxel(
            occupancy,
            blockX: -3, blockY: 0, blockZ: -2,
            originX: -4, originY: 0.53125, originZ: -1.46875,
            directionX: 1, directionY: 0, directionZ: 0,
            segmentEnter: 1, segmentExit: 2,
            entryNormalX: 0, entryNormalY: 0, entryNormalZ: 0,
            out double hitTime, out var hitNormal) ||
            Math.Abs(hitTime - 1.5) > 1e-8 ||
            hitNormal != (-1.0, 0.0, 0.0))
            throw new InvalidOperationException(
                "Custom-shape picking must pass through empty 16³ cut-outs and return the first occupied surface at signed world coordinates.");

        // The incoming parent-face normal must be retained for a camera-inside
        // or segment-start-inside hit when no fine boundary has been crossed.
        if (!CustomShapeRayTraversal.TryHitOccupiedVoxel(
            occupancy,
            blockX: -3, blockY: 0, blockZ: -2,
            originX: -2.5, originY: 0.53125, originZ: -1.46875,
            directionX: 1, directionY: 0, directionZ: 0,
            segmentEnter: 0, segmentExit: 1,
            entryNormalX: 1, entryNormalY: 0, entryNormalZ: 0,
            out _, out hitNormal) ||
            hitNormal != (1.0, 0.0, 0.0))
            throw new InvalidOperationException(
                "Custom-shape picking must retain the correct entry face when tracing begins inside the parent block.");

        // A segment ending before the occupied fine voxel must not report a hit.
        if (CustomShapeRayTraversal.TryHitOccupiedVoxel(
            occupancy,
            blockX: -3, blockY: 0, blockZ: -2,
            originX: -4, originY: 0.53125, originZ: -1.46875,
            directionX: 1, directionY: 0, directionZ: 0,
            segmentEnter: 1, segmentExit: 1.4,
            entryNormalX: 0, entryNormalY: 0, entryNormalZ: 0,
            out _, out _))
            throw new InvalidOperationException(
                "A custom-shape hit beyond the parent-block segment exit must be rejected.");

        // An empty custom shape never becomes a solid placement surface.
        Array.Clear(occupancy);
        if (CustomShapeRayTraversal.TryHitOccupiedVoxel(
            occupancy,
            blockX: -3, blockY: 0, blockZ: -2,
            originX: -4, originY: 0.53125, originZ: -1.46875,
            directionX: 1, directionY: 0, directionZ: 0,
            segmentEnter: 1, segmentExit: 2,
            entryNormalX: -1, entryNormalY: 0, entryNormalZ: 0,
            out _, out _))
            throw new InvalidOperationException("An empty custom-shape occupancy must never be pickable.");
    }

    private static void VerifyFirstPersonPointerSourceRouting()
    {
        static void Expect(
            PointerButtonInputSource expected,
            PointerButtonInputSource actual,
            string scenario)
        {
            if (actual != expected)
                throw new InvalidOperationException(
                    $"First-person pointer source resolution failed for {scenario}: expected {expected}, got {actual}.");
        }

        static void ExpectActive(
            bool expected,
            bool isInteractive,
            bool menuOpen,
            bool rawInputRegistered,
            bool nativeRendererStarted,
            PointerButtonInputSource source,
            string scenario)
        {
            bool actual = FirstPersonPointerInputRules.IsSourceActive(
                isInteractive, menuOpen, rawInputRegistered, nativeRendererStarted, source);
            if (actual != expected)
                throw new InvalidOperationException(
                    $"First-person pointer source activation failed for {scenario} ({source}): expected {expected}, got {actual}.");
        }

        Expect(PointerButtonInputSource.None,
            FirstPersonPointerInputRules.Resolve(false, false, true, true),
            "Spectate view");
        Expect(PointerButtonInputSource.None,
            FirstPersonPointerInputRules.Resolve(true, true, true, true),
            "interactive menu");
        Expect(PointerButtonInputSource.RawInput,
            FirstPersonPointerInputRules.Resolve(true, false, true, true),
            "registered Raw Input with native renderer");
        Expect(PointerButtonInputSource.NativeRenderer,
            FirstPersonPointerInputRules.Resolve(true, false, false, true),
            "native renderer fallback");
        Expect(PointerButtonInputSource.Wpf,
            FirstPersonPointerInputRules.Resolve(true, false, false, false),
            "WPF fallback without native renderer");

        // Spectate and menu editing still arrive through the viewport's native
        // and WPF routes. Raw Input dispatch itself is separately gated by the
        // interactive-gameplay check in the Raw Input event handler.
        ExpectActive(false, false, false, false, false,
            PointerButtonInputSource.None, "inactive source in Spectate");
        ExpectActive(true, false, false, false, false,
            PointerButtonInputSource.Wpf, "WPF viewport editing in Spectate");
        ExpectActive(true, false, false, false, true,
            PointerButtonInputSource.NativeRenderer, "native viewport editing in Spectate");
        ExpectActive(true, true, true, true, true,
            PointerButtonInputSource.Wpf, "WPF menu editing");
        ExpectActive(true, true, true, true, true,
            PointerButtonInputSource.NativeRenderer, "native menu editing");
        ExpectActive(false, true, true, true, true,
            PointerButtonInputSource.PhysicalRecovery, "no physical recovery while menu is open");

        // Raw Input is primary, while the native callback remains an accepted
        // mirror/fallback. WPF must not replay the native renderer's transition.
        ExpectActive(true, true, false, true, true,
            PointerButtonInputSource.RawInput, "Raw Input primary");
        ExpectActive(true, true, false, true, true,
            PointerButtonInputSource.NativeRenderer, "native mirror while Raw Input is registered");
        ExpectActive(false, true, false, true, true,
            PointerButtonInputSource.Wpf, "WPF suppressed while native renderer is active");
        ExpectActive(true, true, false, true, true,
            PointerButtonInputSource.PhysicalRecovery, "physical release recovery during gameplay");

        // If the native renderer is unavailable, WPF remains an active backup
        // even when Raw Input registered; otherwise it is the only route.
        ExpectActive(true, true, false, true, false,
            PointerButtonInputSource.RawInput, "Raw Input without native renderer");
        ExpectActive(false, true, false, true, false,
            PointerButtonInputSource.NativeRenderer, "unavailable native renderer");
        ExpectActive(true, true, false, true, false,
            PointerButtonInputSource.Wpf, "WPF backup when native renderer is unavailable");
        ExpectActive(false, true, false, false, true,
            PointerButtonInputSource.RawInput, "Raw Input unavailable");
        ExpectActive(true, true, false, false, true,
            PointerButtonInputSource.NativeRenderer, "native fallback without Raw Input");
        ExpectActive(false, true, false, false, true,
            PointerButtonInputSource.Wpf, "WPF suppressed when native fallback is active");
        ExpectActive(true, true, false, false, false,
            PointerButtonInputSource.Wpf, "WPF is the only gameplay route");

        if (!FirstPersonPointerInputRules.ShouldCaptureNativePointer(true) ||
            FirstPersonPointerInputRules.ShouldCaptureNativePointer(false))
            throw new InvalidOperationException(
                "Native pointer capture must mirror the authoritative pointer-lock state.");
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
