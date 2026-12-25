namespace VoxelForge.Native;

internal readonly record struct PlayerMovementKeys(
    bool Forward,
    bool Left,
    bool Back,
    bool Right,
    bool Up,
    bool Down,
    bool Sprint)
{
    public bool AnyMovementKeyDown =>
        Forward || Left || Back || Right || Up || Down || Sprint;
}

internal readonly record struct PlayerMovementVector(double X, double Y, double Z)
{
    public double LengthSquared => X * X + Y * Y + Z * Z;

    public PlayerMovementVector Normalized()
    {
        double lengthSquared = LengthSquared;
        if (lengthSquared <= 1e-8)
            return default;
        double inverseLength = 1.0 / Math.Sqrt(lengthSquared);
        return new PlayerMovementVector(X * inverseLength, Y * inverseLength, Z * inverseLength);
    }

    public static PlayerMovementVector operator +(PlayerMovementVector left, PlayerMovementVector right) =>
        new(left.X + right.X, left.Y + right.Y, left.Z + right.Z);

    public static PlayerMovementVector operator -(PlayerMovementVector left, PlayerMovementVector right) =>
        new(left.X - right.X, left.Y - right.Y, left.Z - right.Z);

    public static PlayerMovementVector operator *(PlayerMovementVector vector, double scale) =>
        new(vector.X * scale, vector.Y * scale, vector.Z * scale);
}

internal readonly record struct PlayerMovementPoseSnapshot(
    int Revision,
    PlayerPosition Eye,
    double Yaw,
    double Pitch,
    long PoseSequence,
    long InputSequence);

internal static class PlayerMovementPoseSelector
{
    // The simulation's locked pose is canonical. The mailbox is only a
    // fallback when no canonical pose for the stopped revision is available.
    public static PlayerMovementPoseSnapshot? SelectForRestart(
        int stoppedRevision,
        PlayerMovementPoseSnapshot? canonicalPose,
        PlayerMovementPoseSnapshot? pendingPose)
    {
        if (canonicalPose is PlayerMovementPoseSnapshot canonical &&
            canonical.Revision == stoppedRevision)
            return canonical;

        if (pendingPose is PlayerMovementPoseSnapshot pending &&
            pending.Revision == stoppedRevision)
            return pending;

        return null;
    }
}

internal static class PlayerMovementRules
{
    public const int SimulationTickMilliseconds = 8;
    public const double WalkSpeedBlocksPerSecond = 4.3;
    public const double SprintMultiplier = 1.3;
    public const double MaximumFrameDeltaSeconds = 0.05;
    public const int VirtualKeyLeftShift = 0xA0;
    public const int VirtualKeyRightShift = 0xA1;

    public static bool IsDownMovementKeyPressed(bool leftShiftDown, bool rightShiftDown) =>
        leftShiftDown || rightShiftDown;

    public static double AdjustMoveSpeedFromWheel(double currentSpeed, double wheelDelta)
    {
        double speed = double.IsFinite(currentSpeed) ? currentSpeed : 1.0;
        speed = Math.Clamp(speed, 1.0, 10.0);
        if (!double.IsFinite(wheelDelta) || wheelDelta == 0) return speed;
        return Math.Clamp(speed + Math.Sign(wheelDelta) * 0.5, 1.0, 10.0);
    }

    public static double ClampFrameDeltaSeconds(double frameDeltaSeconds)
    {
        if (!double.IsFinite(frameDeltaSeconds) || frameDeltaSeconds <= 0)
            return 0;
        return Math.Min(frameDeltaSeconds, MaximumFrameDeltaSeconds);
    }

    public static PlayerMovementVector GetNormalizedDirection(double yaw, PlayerMovementKeys keys)
    {
        if (!double.IsFinite(yaw))
            return default;

        var direction = new PlayerMovementVector(0, 0, 0);
        double forwardX = -Math.Sin(yaw);
        double forwardZ = -Math.Cos(yaw);
        double rightX = Math.Cos(yaw);
        double rightZ = -Math.Sin(yaw);

        if (keys.Forward) direction += new PlayerMovementVector(forwardX, 0, forwardZ);
        if (keys.Back) direction -= new PlayerMovementVector(forwardX, 0, forwardZ);
        if (keys.Right) direction += new PlayerMovementVector(rightX, 0, rightZ);
        if (keys.Left) direction -= new PlayerMovementVector(rightX, 0, rightZ);
        if (keys.Up) direction += new PlayerMovementVector(0, 1, 0);
        if (keys.Down) direction -= new PlayerMovementVector(0, 1, 0);
        return direction.Normalized();
    }

    public static PlayerMovementVector CalculateDisplacement(
        double yaw,
        PlayerMovementKeys keys,
        double frameDeltaSeconds,
        double moveSpeed)
    {
        PlayerMovementVector direction = GetNormalizedDirection(yaw, keys);
        if (direction.LengthSquared <= 1e-8)
            return default;

        double dt = ClampFrameDeltaSeconds(frameDeltaSeconds);
        double configuredSpeed = double.IsFinite(moveSpeed) ? Math.Max(0, moveSpeed) : 0;
        double speed = WalkSpeedBlocksPerSecond * configuredSpeed *
            (keys.Sprint ? SprintMultiplier : 1.0);
        return direction * (speed * dt);
    }
}

/// <summary>
/// A simulation restarted after focus/menu transitions must not inherit a key
/// that was physically held across the transition. It waits for all movement
/// keys to be released once, then accepts subsequent fresh presses normally.
/// </summary>
internal sealed class MovementKeyReleaseGate
{
    private bool _awaitingRelease;

    public void Reset(bool anyMovementKeyDown) => _awaitingRelease = anyMovementKeyDown;

    public bool IsMovementInputEnabled(bool anyMovementKeyDown)
    {
        if (_awaitingRelease && !anyMovementKeyDown)
            _awaitingRelease = false;
        return !_awaitingRelease;
    }
}
