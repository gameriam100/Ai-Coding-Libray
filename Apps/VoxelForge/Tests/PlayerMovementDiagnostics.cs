namespace VoxelForge.Native;

internal static class PlayerMovementDiagnostics
{
    private const double PlayerWidth = 0.6;
    private const double PlayerHeight = 1.8;
    private const double PlayerEyeHeight = 1.62;

    public static void RunAll()
    {
        VerifyFixedTickAndFrameDeltaClamp();
        VerifyNormalizedMovementAcrossFrameRates();
        VerifyYawRelativeCreativeControls();
        VerifyMovementKeyReleaseAfterRestart();
        VerifyLatestCameraPoseHandoff();
        VerifyShiftDownwardMovementBindings();
        VerifyMouseWheelMovementSpeedRules();
        VerifyWorldBoundariesIncludingNoClip();
        VerifyRegularBlockCollisionAndWallSliding();
        VerifyMirroredWallSliding();
        VerifyVerticalCollision();
        VerifyCornerBlocking();
        VerifyNegativeCoordinateCollision();
        VerifyThinMicroVoxelSweep();
        VerifyCompressedMicroVoxelCollision();
        VerifyMicroVoxelWallSliding();
        VerifyHighSpeedCollision();
        VerifyCustomShapeOccupancy();
        VerifyCustomShapeWallSliding();
    }

    private static void VerifyFixedTickAndFrameDeltaClamp()
    {
        if (PlayerMovementRules.SimulationTickMilliseconds != 8)
            throw new InvalidOperationException("Player simulation cadence changed from its documented 8 ms interval.");

        AssertNear(PlayerMovementRules.ClampFrameDeltaSeconds(0.25), 0.05,
            "Frame delta upper clamp");
        AssertNear(PlayerMovementRules.ClampFrameDeltaSeconds(-0.1), 0,
            "Negative frame delta");
        AssertNear(PlayerMovementRules.ClampFrameDeltaSeconds(double.NaN), 0,
            "Non-finite frame delta");

        PlayerMovementVector clampedStep = PlayerMovementRules.CalculateDisplacement(
            0, new PlayerMovementKeys(Forward: true, Left: false, Back: false,
                Right: false, Up: false, Down: false, Sprint: false),
            0.25, 1.0);
        AssertNear(Math.Sqrt(clampedStep.LengthSquared),
            PlayerMovementRules.WalkSpeedBlocksPerSecond * 0.05,
            "Maximum simulated movement step");
    }

    private static void VerifyNormalizedMovementAcrossFrameRates()
    {
        var diagonal = new PlayerMovementKeys(
            Forward: true, Left: false, Back: false, Right: true,
            Up: false, Down: false, Sprint: false);
        PlayerMovementVector direction = PlayerMovementRules.GetNormalizedDirection(0, diagonal);
        AssertNear(direction.LengthSquared, 1.0, "Normalized diagonal direction");
        AssertNear(Math.Abs(direction.X), Math.Sqrt(0.5), "Diagonal horizontal component");
        AssertNear(Math.Abs(direction.Z), Math.Sqrt(0.5), "Diagonal forward component");

        PlayerMovementVector reference = AccumulateMovement(30, diagonal);
        foreach (int frameRate in new[] { 60, 120, 144, 240 })
        {
            PlayerMovementVector actual = AccumulateMovement(frameRate, diagonal);
            AssertNear(actual.X, reference.X, $"{frameRate} Hz horizontal displacement");
            AssertNear(actual.Y, reference.Y, $"{frameRate} Hz vertical displacement");
            AssertNear(actual.Z, reference.Z, $"{frameRate} Hz depth displacement");
        }

        AssertNear(Math.Sqrt(reference.LengthSquared),
            PlayerMovementRules.WalkSpeedBlocksPerSecond,
            "One-second normalized diagonal travel distance");
    }

    private static PlayerMovementVector AccumulateMovement(int frameRate, PlayerMovementKeys keys)
    {
        var total = new PlayerMovementVector(0, 0, 0);
        double dt = 1.0 / frameRate;
        for (int frame = 0; frame < frameRate; frame++)
        {
            PlayerMovementVector step = PlayerMovementRules.CalculateDisplacement(
                0, keys, dt, moveSpeed: 1);
            total += step;
        }
        return total;
    }

    private static void VerifyYawRelativeCreativeControls()
    {
        var forward = new PlayerMovementKeys(
            Forward: true, Left: false, Back: false, Right: false,
            Up: false, Down: false, Sprint: false);
        var right = new PlayerMovementKeys(
            Forward: false, Left: false, Back: false, Right: true,
            Up: false, Down: false, Sprint: false);

        PlayerMovementVector north = PlayerMovementRules.GetNormalizedDirection(0, forward);
        AssertNear(north.X, 0, "Yaw-zero forward X");
        AssertNear(north.Z, -1, "Yaw-zero forward Z");

        PlayerMovementVector east = PlayerMovementRules.GetNormalizedDirection(0, right);
        AssertNear(east.X, 1, "Yaw-zero right X");
        AssertNear(east.Z, 0, "Yaw-zero right Z");

        PlayerMovementVector rotatedForward =
            PlayerMovementRules.GetNormalizedDirection(Math.PI / 2, forward);
        AssertNear(rotatedForward.X, -1, "Quarter-turn forward X");
        AssertNear(rotatedForward.Z, 0, "Quarter-turn forward Z");

        var forwardAndAscend = forward with { Up = true };
        PlayerMovementVector verticalDiagonal =
            PlayerMovementRules.GetNormalizedDirection(0, forwardAndAscend);
        AssertNear(verticalDiagonal.LengthSquared, 1, "Forward-plus-ascend normalized direction");
        AssertNear(verticalDiagonal.Y, Math.Sqrt(0.5), "Forward-plus-ascend vertical component");
        AssertNear(verticalDiagonal.Z, -Math.Sqrt(0.5), "Forward-plus-ascend horizontal component");

        var opposed = forward with { Back = true };
        AssertNear(PlayerMovementRules.GetNormalizedDirection(0, opposed).LengthSquared, 0,
            "Opposing forward/back inputs cancel");
        AssertNear(PlayerMovementRules.CalculateDisplacement(
            0, default, 0.008, 1).LengthSquared, 0,
            "Creative movement has no gravity or idle drift");

        PlayerMovementVector walk = PlayerMovementRules.CalculateDisplacement(
            0, right, 0.016, 1);
        PlayerMovementVector sprint = PlayerMovementRules.CalculateDisplacement(
            0, right with { Sprint = true }, 0.016, 1);
        AssertNear(Math.Sqrt(sprint.LengthSquared) / Math.Sqrt(walk.LengthSquared),
            PlayerMovementRules.SprintMultiplier,
            "Ctrl sprint multiplier");
    }

    private static void VerifyMovementKeyReleaseAfterRestart()
    {
        foreach (string transition in new[] { "focus loss", "gameplay menu opening", "gameplay exit" })
        {
            var gate = new MovementKeyReleaseGate();
            var heldKeys = new PlayerMovementKeys(
                Forward: true, Left: false, Back: false, Right: true,
                Up: false, Down: false, Sprint: false);
            gate.Reset(heldKeys.AnyMovementKeyDown);

            if (gate.IsMovementInputEnabled(heldKeys.AnyMovementKeyDown))
                throw new InvalidOperationException(
                    $"Movement keys held across {transition} must not resume movement.");

            // Releasing W while D remains held must keep the gate closed.
            PlayerMovementKeys oneKeyStillHeld = heldKeys with { Forward = false };
            if (gate.IsMovementInputEnabled(oneKeyStillHeld.AnyMovementKeyDown))
                throw new InvalidOperationException(
                    $"Movement re-armed after {transition} while D was still held.");

            if (!gate.IsMovementInputEnabled(default(PlayerMovementKeys).AnyMovementKeyDown))
                throw new InvalidOperationException(
                    $"Releasing every movement key after {transition} must re-arm input.");

            PlayerMovementKeys freshPress = default(PlayerMovementKeys) with { Up = true };
            if (!gate.IsMovementInputEnabled(freshPress.AnyMovementKeyDown))
                throw new InvalidOperationException(
                    $"A fresh movement key press after {transition} must move normally.");
        }

        var idleGate = new MovementKeyReleaseGate();
        idleGate.Reset(anyMovementKeyDown: false);
        if (!idleGate.IsMovementInputEnabled(anyMovementKeyDown: true))
            throw new InvalidOperationException(
                "A simulation started with no held keys must accept input immediately.");
    }

    private static void VerifyLatestCameraPoseHandoff()
    {
        const int stoppedRevision = 42;
        var canonical = new PlayerMovementPoseSnapshot(
            stoppedRevision, new PlayerPosition(4.25, 5.5, 6.75),
            1.25, -0.35, PoseSequence: 108, InputSequence: 93);
        var pending = new PlayerMovementPoseSnapshot(
            stoppedRevision, new PlayerPosition(1, 2, 3),
            0.25, 0.15, PoseSequence: 107, InputSequence: 92);

        PlayerMovementPoseSnapshot? selected =
            PlayerMovementPoseSelector.SelectForRestart(stoppedRevision, canonical, pending);
        if (selected != canonical)
            throw new InvalidOperationException(
                "Gameplay restart must prefer the latest canonical simulation pose over an older queued snapshot.");

        var staleCanonical = canonical with { Revision = stoppedRevision - 1 };
        selected = PlayerMovementPoseSelector.SelectForRestart(
            stoppedRevision, staleCanonical, pending);
        if (selected != pending)
            throw new InvalidOperationException(
                "A queued camera snapshot for the stopped revision must be used when the canonical pose is stale.");

        var stalePending = pending with { Revision = stoppedRevision - 1 };
        selected = PlayerMovementPoseSelector.SelectForRestart(
            stoppedRevision, staleCanonical, stalePending);
        if (selected is not null)
            throw new InvalidOperationException(
                "A snapshot from an older gameplay revision must never seed the next movement session.");
    }

    private static void VerifyShiftDownwardMovementBindings()
    {
        foreach ((bool leftShift, bool rightShift, string label) in new[]
        {
            (true, false, "Left Shift"),
            (false, true, "Right Shift")
        })
        {
            if (!PlayerMovementRules.IsDownMovementKeyPressed(leftShift, rightShift))
                throw new InvalidOperationException($"{label} must be recognized as a downward movement key.");
            var descend = new PlayerMovementKeys(
                Forward: false, Left: false, Back: false, Right: false,
                Up: false,
                Down: PlayerMovementRules.IsDownMovementKeyPressed(leftShift, rightShift),
                Sprint: false);
            AssertNear(PlayerMovementRules.GetNormalizedDirection(0, descend).Y, -1,
                $"{label} downward movement binding");
        }

        if (PlayerMovementRules.IsDownMovementKeyPressed(false, false))
            throw new InvalidOperationException("Downward movement must stop when neither Shift key is held.");
    }

    private static void VerifyMouseWheelMovementSpeedRules()
    {
        AssertNear(PlayerMovementRules.AdjustMoveSpeedFromWheel(4.0, 120), 4.5,
            "Forward wheel movement speed increase");
        AssertNear(PlayerMovementRules.AdjustMoveSpeedFromWheel(4.0, -120), 3.5,
            "Backward wheel movement speed decrease");
        AssertNear(PlayerMovementRules.AdjustMoveSpeedFromWheel(9.8, 120), 10.0,
            "Wheel speed maximum clamp");
        AssertNear(PlayerMovementRules.AdjustMoveSpeedFromWheel(1.2, -120), 1.0,
            "Wheel speed minimum clamp");
        AssertNear(PlayerMovementRules.AdjustMoveSpeedFromWheel(4.0, 0), 4.0,
            "Zero wheel delta leaves movement speed unchanged");
    }

    private static void VerifyWorldBoundariesIncludingNoClip()
    {
        var fullBlocks = new CollisionOccupancyMap();
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-2, 2, PlayerEyeHeight, 12, -3, 3);
        var start = new PlayerPosition(1.9, 2.0, -2.9);

        PlayerPosition noClipPositive = PlayerCollisionResolver.Move(
            start, new PlayerPosition(10, 20, -10), true,
            PlayerWidth, PlayerHeight, PlayerEyeHeight, bounds,
            fullBlocks, microVoxels, customShapes);
        AssertNear(noClipPositive.X, 2, "Noclip positive X world boundary");
        AssertNear(noClipPositive.Y, 12, "Noclip upper Y world boundary");
        AssertNear(noClipPositive.Z, -3, "Noclip negative Z world boundary");

        PlayerPosition noClipNegative = PlayerCollisionResolver.Move(
            start, new PlayerPosition(-10, -10, 10), true,
            PlayerWidth, PlayerHeight, PlayerEyeHeight, bounds,
            fullBlocks, microVoxels, customShapes);
        AssertNear(noClipNegative.X, -2, "Noclip negative X world boundary");
        AssertNear(noClipNegative.Y, PlayerEyeHeight, "Noclip lower Y world boundary");
        AssertNear(noClipNegative.Z, 3, "Noclip positive Z world boundary");

        PlayerPosition collidablePositive = PlayerCollisionResolver.Move(
            start, new PlayerPosition(10, -10, -10), false,
            PlayerWidth, PlayerHeight, PlayerEyeHeight, bounds,
            fullBlocks, microVoxels, customShapes);
        AssertNear(collidablePositive.X, 2, "Collidable positive X world boundary");
        AssertNear(collidablePositive.Y, PlayerEyeHeight, "Collidable lower Y world boundary");
        AssertNear(collidablePositive.Z, -3, "Collidable negative Z world boundary");

        PlayerPosition collidableNegative = PlayerCollisionResolver.Move(
            start, new PlayerPosition(-10, 20, 10), false,
            PlayerWidth, PlayerHeight, PlayerEyeHeight, bounds,
            fullBlocks, microVoxels, customShapes);
        AssertNear(collidableNegative.X, -2, "Collidable negative X world boundary");
        AssertNear(collidableNegative.Y, 12, "Collidable upper Y world boundary");
        AssertNear(collidableNegative.Z, 3, "Collidable positive Z world boundary");

        PlayerPosition clampedStart = PlayerCollisionResolver.Move(
            new PlayerPosition(20, -5, -20), default, false,
            PlayerWidth, PlayerHeight, PlayerEyeHeight, bounds,
            fullBlocks, microVoxels, customShapes);
        AssertNear(clampedStart.X, 2, "Out-of-range starting X is clamped");
        AssertNear(clampedStart.Y, PlayerEyeHeight, "Out-of-range starting Y is clamped");
        AssertNear(clampedStart.Z, -3, "Out-of-range starting Z is clamped");
    }

    private static void VerifyRegularBlockCollisionAndWallSliding()
    {
        var fullBlocks = new CollisionOccupancyMap();
        fullBlocks.SetOccupied(new Cell(1, 0, 0));
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);

        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.6, 0, 0.5),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.X, 0.699, 0.701,
            "Player must stop at the regular-block contact face");
        AssertNear(moved.Z, 1.0,
            "Axis-separated movement must slide along a regular-block wall");
    }

    private static void VerifyMirroredWallSliding()
    {
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);
        var emptyMicro = new CollisionOccupancyMap();
        var emptyShapes = new CustomShapeCollisionMap();

        var xWall = new CollisionOccupancyMap();
        xWall.SetOccupied(new Cell(1, 0, 0));
        PlayerPosition alongXWall = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.6, 0, 0.5),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, xWall, emptyMicro, emptyShapes);
        AssertBetween(alongXWall.X, 0.699, 0.701, "X wall contact");
        AssertNear(alongXWall.Z, 1.0, "Movement must continue along an X-facing wall");

        var zWall = new CollisionOccupancyMap();
        zWall.SetOccupied(new Cell(0, 0, 1));
        PlayerPosition alongZWall = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.5, 0, 0.6),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, zWall, emptyMicro, emptyShapes);
        AssertNear(alongZWall.X, 1.0, "Movement must continue along a Z-facing wall");
        AssertBetween(alongZWall.Z, 0.699, 0.701, "Z wall contact");

        AssertNear(alongXWall.X, alongZWall.Z,
            "Mirrored wall contacts must have the same clearance");
        AssertNear(alongXWall.Z, alongZWall.X,
            "Mirrored wall slides must have the same free-axis displacement");
    }

    private static void VerifyNegativeCoordinateCollision()
    {
        var fullBlocks = new CollisionOccupancyMap();
        fullBlocks.SetOccupied(new Cell(-1, 0, 0));
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);

        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(-1.5, 0, 0),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.X, 0.299, 0.301,
            "Negative-coordinate blocks must stop movement at their positive contact face");
    }

    private static void VerifyVerticalCollision()
    {
        var fullBlocks = new CollisionOccupancyMap();
        fullBlocks.SetOccupied(new Cell(0, 2, 0));
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);

        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0, 0.6, 0),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.Y, 1.819, 1.821,
            "Space ascent must stop at the underside of a regular-block ceiling");
    }

    private static void VerifyCornerBlocking()
    {
        var fullBlocks = new CollisionOccupancyMap();
        fullBlocks.SetOccupied(new Cell(1, 0, 0));
        fullBlocks.SetOccupied(new Cell(0, 0, 1));
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);

        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.5, 0, 0.5),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.X, 0.699, 0.701,
            "A solid corner must stop horizontal X movement at contact");
        AssertBetween(moved.Z, 0.699, 0.701,
            "A solid corner must stop horizontal Z movement at contact");
    }

    private static void VerifyThinMicroVoxelSweep()
    {
        var fullBlocks = new CollisionOccupancyMap();
        var microVoxels = new CollisionOccupancyMap();
        microVoxels.SetOccupied(new Cell(16, 0, 8));
        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);

        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.8, 0, 0),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.X, 0.699, 0.701,
            "A fast movement step must not tunnel through a single 16³ microvoxel");
    }

    private static void VerifyCompressedMicroVoxelCollision()
    {
        var fullBlocks = new CollisionOccupancyMap();
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var wall = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(16, 0, 0, 31, 31, 15), 1);
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);

        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(1.0, 0, 0),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes,
            (min, max) => wall.IntersectsOccupied(new MicroVoxelRegionBounds(
                min.X, min.Y, min.Z, max.X, max.Y, max.Z)));

        AssertBetween(moved.X, 0.699, 0.701,
            "Compressed microvoxel wall must stop the player at its exposed face");
    }

    private static void VerifyMicroVoxelWallSliding()
    {
        var fullBlocks = new CollisionOccupancyMap();
        var microVoxels = new CollisionOccupancyMap();
        // A continuous 1/16-block wall crosses both horizontal and vertical
        // occupancy pages; the player must stop at it and still slide along it.
        for (int y = 0; y < 32; y++)
        for (int z = 0; z < 32; z++)
            microVoxels.SetOccupied(new Cell(16, y, z));

        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);
        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.8, 0, 0.5),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.X, 0.699, 0.701,
            "A thin microvoxel wall must stop the player at its contact face");
        AssertNear(moved.Z, 1.0,
            "The player must slide along a thin microvoxel wall without sticking");
    }

    private static void VerifyHighSpeedCollision()
    {
        var fullBlocks = new CollisionOccupancyMap();
        fullBlocks.SetOccupied(new Cell(2, 0, 0));
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);
        var maximumSprint = new PlayerMovementKeys(
            Forward: false, Left: false, Back: false, Right: true,
            Up: false, Down: false, Sprint: true);
        PlayerMovementVector displacement = PlayerMovementRules.CalculateDisplacement(
            0, maximumSprint, PlayerMovementRules.MaximumFrameDeltaSeconds, moveSpeed: 10);
        AssertNear(displacement.X, 2.795,
            "Maximum configured sprint displacement for a clamped frame");

        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(displacement.X, displacement.Y, displacement.Z),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.X, 1.699, 1.701,
            "Swept collision must stop maximum-speed movement before a full block");
    }

    private static void VerifyCustomShapeOccupancy()
    {
        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);
        var customCell = new Cell(1, 0, 0);

        var fullBlocks = new CollisionOccupancyMap();
        fullBlocks.SetOccupied(customCell);
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var occupiedShape = new bool[16 * 16 * 16];
        occupiedShape[8 * 16] = true;
        customShapes.Set(customCell, occupiedShape);

        PlayerPosition blocked = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.8, 0, 0),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);
        AssertBetween(blocked.X, 0.699, 0.701,
            "Packed custom-shape occupancy must block its occupied microcell");

        var edgeOnlyShapes = new CustomShapeCollisionMap();
        var edgeOnlyShape = new bool[16 * 16 * 16];
        edgeOnlyShape[15 * 16] = true;
        edgeOnlyShapes.Set(customCell, edgeOnlyShape);
        PlayerPosition clear = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.8, 0, 0),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, edgeOnlyShapes);
        AssertNear(clear.X, 1.3,
            "Custom parent blocks must not collide outside their occupied microvoxels");
    }

    private static void VerifyCustomShapeWallSliding()
    {
        var customCell = new Cell(1, 0, 0);
        var fullBlocks = new CollisionOccupancyMap();
        fullBlocks.SetOccupied(customCell);
        var microVoxels = new CollisionOccupancyMap();
        var customShapes = new CustomShapeCollisionMap();
        var shape = new bool[16 * 16 * 16];

        // Occupy the x=0 face of the custom shape, leaving the far x face empty.
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
            shape[(y * 16 + z) * 16] = true;
        customShapes.Set(customCell, shape);

        var bounds = new PlayerCollisionBounds(-10, 10, PlayerEyeHeight, 20, -10, 10);
        PlayerPosition moved = PlayerCollisionResolver.Move(
            new PlayerPosition(0.5, PlayerEyeHeight, 0.5),
            new PlayerPosition(0.8, 0, 0.5),
            false, PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds, fullBlocks, microVoxels, customShapes);

        AssertBetween(moved.X, 0.699, 0.701,
            "Occupied custom-shape face must stop the player");
        AssertNear(moved.Z, 1.0,
            "Unblocked motion parallel to a custom-shape face must continue");
    }

    private static void AssertBetween(double actual, double minimum, double maximum, string description)
    {
        if (actual < minimum || actual > maximum)
            throw new InvalidOperationException(
                $"{description}: expected [{minimum:0.######}, {maximum:0.######}], got {actual:0.######}.");
    }

    private static void AssertNear(double actual, double expected, string description)
    {
        if (Math.Abs(actual - expected) > 1e-6)
            throw new InvalidOperationException(
                $"{description}: expected {expected:0.######}, got {actual:0.######}.");
    }
}
