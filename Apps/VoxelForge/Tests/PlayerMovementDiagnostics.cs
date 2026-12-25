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
        VerifyCornerBlocking();
        VerifyNegativeCoordinateCollision();
        VerifyThinMicroVoxelSweep();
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
        foreach (int frameRate in new[] { 60, 120 })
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
            gate.Reset(anyMovementKeyDown: true);

            if (gate.IsMovementInputEnabled(anyMovementKeyDown: true))
                throw new InvalidOperationException(
                    $"A movement key held across {transition} must not resume movement.");

            // Releasing only one of several held controls is not enough to re-arm.
            if (gate.IsMovementInputEnabled(anyMovementKeyDown: true))
                throw new InvalidOperationException(
                    $"Movement remained enabled after {transition} while another key was held.");

            if (!gate.IsMovementInputEnabled(anyMovementKeyDown: false))
                throw new InvalidOperationException(
                    $"Releasing every movement key after {transition} must re-arm input.");

            if (!gate.IsMovementInputEnabled(anyMovementKeyDown: true))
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

        PlayerPosition noClip = PlayerCollisionResolver.Move(
            start, new PlayerPosition(10, 20, -10), true,
            PlayerWidth, PlayerHeight, PlayerEyeHeight, bounds,
            fullBlocks, microVoxels, customShapes);
        AssertNear(noClip.X, 2, "Noclip positive X world boundary");
        AssertNear(noClip.Y, 12, "Noclip upper world boundary");
        AssertNear(noClip.Z, -3, "Noclip negative Z world boundary");

        PlayerPosition collidable = PlayerCollisionResolver.Move(
            start, new PlayerPosition(10, -10, -10), false,
            PlayerWidth, PlayerHeight, PlayerEyeHeight, bounds,
            fullBlocks, microVoxels, customShapes);
        AssertNear(collidable.X, 2, "Collidable positive X world boundary");
        AssertNear(collidable.Y, PlayerEyeHeight, "Collidable lower world boundary");
        AssertNear(collidable.Z, -3, "Collidable negative Z world boundary");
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
