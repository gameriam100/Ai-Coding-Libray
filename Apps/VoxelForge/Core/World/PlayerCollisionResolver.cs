namespace VoxelForge.Native;

internal readonly record struct PlayerPosition(double X, double Y, double Z);

internal readonly record struct PlayerCollisionBounds(
    double MinX, double MaxX,
    double MinY, double MaxY,
    double MinZ, double MaxZ)
{
    public PlayerPosition Clamp(PlayerPosition position) => new(
        Math.Clamp(position.X, MinX, MaxX),
        Math.Clamp(position.Y, MinY, MaxY),
        Math.Clamp(position.Z, MinZ, MaxZ));
}

/// <summary>
/// Shared first-person AABB collision sweep. The player moves one axis at a
/// time, but each axis is swept in sub-microvoxel increments so thin 16³
/// occupancy cells cannot be skipped by a long frame or fast movement setting.
/// </summary>
internal static class PlayerCollisionResolver
{
    private const double CollisionEpsilon = 0.0001;
    private const double MaximumSweepStep = 1.0 / 32.0;
    private const int ContactRefinementIterations = 20;

    public static PlayerPosition Move(
        PlayerPosition eye,
        PlayerPosition delta,
        bool noClip,
        double playerWidth,
        double playerHeight,
        double playerEyeHeight,
        PlayerCollisionBounds bounds,
        CollisionOccupancyMap fullBlockOccupancy,
        CollisionOccupancyMap microVoxelOccupancy,
        CustomShapeCollisionMap customShapeOccupancy,
        Func<Cell, Cell, bool>? compressedMicroVoxelIntersects = null)
    {
        ArgumentNullException.ThrowIfNull(fullBlockOccupancy);
        ArgumentNullException.ThrowIfNull(microVoxelOccupancy);
        ArgumentNullException.ThrowIfNull(customShapeOccupancy);
        if (playerWidth <= 0 || playerHeight <= 0 ||
            playerEyeHeight < 0 || !double.IsFinite(playerWidth) ||
            !double.IsFinite(playerHeight) || !double.IsFinite(playerEyeHeight))
            throw new ArgumentOutOfRangeException(nameof(playerWidth), "Player collision dimensions must be finite and positive.");

        eye = bounds.Clamp(eye);
        if (noClip)
            return bounds.Clamp(new PlayerPosition(
                eye.X + delta.X, eye.Y + delta.Y, eye.Z + delta.Z));

        TryMoveAxis(ref eye, delta.X, Axis.X, playerWidth, playerHeight,
            playerEyeHeight, bounds, fullBlockOccupancy, microVoxelOccupancy, customShapeOccupancy,
            compressedMicroVoxelIntersects);
        TryMoveAxis(ref eye, delta.Y, Axis.Y, playerWidth, playerHeight,
            playerEyeHeight, bounds, fullBlockOccupancy, microVoxelOccupancy, customShapeOccupancy,
            compressedMicroVoxelIntersects);
        TryMoveAxis(ref eye, delta.Z, Axis.Z, playerWidth, playerHeight,
            playerEyeHeight, bounds, fullBlockOccupancy, microVoxelOccupancy, customShapeOccupancy,
            compressedMicroVoxelIntersects);
        return eye;
    }

    private static void TryMoveAxis(
        ref PlayerPosition eye,
        double delta,
        Axis axis,
        double playerWidth,
        double playerHeight,
        double playerEyeHeight,
        PlayerCollisionBounds bounds,
        CollisionOccupancyMap fullBlockOccupancy,
        CollisionOccupancyMap microVoxelOccupancy,
        CustomShapeCollisionMap customShapeOccupancy,
        Func<Cell, Cell, bool>? compressedMicroVoxelIntersects)
    {
        if (!double.IsFinite(delta) || Math.Abs(delta) <= 1e-12)
            return;

        int stepCount = Math.Max(1, (int)Math.Ceiling(Math.Abs(delta) / MaximumSweepStep));
        double requestedStep = delta / stepCount;
        for (int stepIndex = 0; stepIndex < stepCount; stepIndex++)
        {
            PlayerPosition start = eye;
            double startCoordinate = GetCoordinate(start, axis);
            double targetCoordinate = Math.Clamp(startCoordinate + requestedStep,
                GetMinimum(bounds, axis), GetMaximum(bounds, axis));
            double actualStep = targetCoordinate - startCoordinate;
            if (Math.Abs(actualStep) <= 1e-12)
                break;

            PlayerPosition candidate = WithCoordinate(start, axis, targetCoordinate);
            if (CanOccupy(candidate, playerWidth, playerHeight, playerEyeHeight,
                fullBlockOccupancy, microVoxelOccupancy, customShapeOccupancy,
                compressedMicroVoxelIntersects))
            {
                eye = candidate;
                continue;
            }

            // Refine the first colliding substep to the last safe point. The
            // short sweep interval is smaller than a 1/16-block microvoxel,
            // so this refinement cannot jump over a thin occupied cell.
            double safeFraction = 0;
            double blockedFraction = 1;
            for (int iteration = 0; iteration < ContactRefinementIterations; iteration++)
            {
                double fraction = (safeFraction + blockedFraction) * 0.5;
                PlayerPosition probe = WithCoordinate(
                    start, axis, startCoordinate + actualStep * fraction);
                if (CanOccupy(probe, playerWidth, playerHeight, playerEyeHeight,
                    fullBlockOccupancy, microVoxelOccupancy, customShapeOccupancy,
                    compressedMicroVoxelIntersects))
                    safeFraction = fraction;
                else
                    blockedFraction = fraction;
            }

            eye = WithCoordinate(start, axis, startCoordinate + actualStep * safeFraction);
            break;
        }
    }

    private static bool CanOccupy(
        PlayerPosition eye,
        double playerWidth,
        double playerHeight,
        double playerEyeHeight,
        CollisionOccupancyMap fullBlockOccupancy,
        CollisionOccupancyMap microVoxelOccupancy,
        CustomShapeCollisionMap customShapeOccupancy,
        Func<Cell, Cell, bool>? compressedMicroVoxelIntersects)
    {
        double radius = playerWidth / 2;
        double feet = eye.Y - playerEyeHeight;
        if (feet < -1e-6)
            return false;

        double head = feet + playerHeight;
        int minX = (int)Math.Floor(eye.X - radius + CollisionEpsilon);
        int maxX = (int)Math.Floor(eye.X + radius - CollisionEpsilon);
        int minY = (int)Math.Floor(feet + CollisionEpsilon);
        int maxY = (int)Math.Floor(head - CollisionEpsilon);
        int minZ = (int)Math.Floor(eye.Z - radius + CollisionEpsilon);
        int maxZ = (int)Math.Floor(eye.Z + radius - CollisionEpsilon);

        for (int blockX = minX; blockX <= maxX; blockX++)
        for (int blockY = minY; blockY <= maxY; blockY++)
        for (int blockZ = minZ; blockZ <= maxZ; blockZ++)
        {
            var blockCell = new Cell(blockX, blockY, blockZ);
            bool fullBlockOccupied = fullBlockOccupancy.IsOccupied(blockCell);
            bool hasCustomShape = customShapeOccupancy.TryGetValue(
                blockCell, out ReadOnlyMemory<ulong> customShape);
            if (fullBlockOccupied && !hasCustomShape)
                return false;

            int microMinX = Math.Max(blockX * 16,
                (int)Math.Floor((eye.X - radius + CollisionEpsilon) * 16));
            int microMaxX = Math.Min(blockX * 16 + 15,
                (int)Math.Floor((eye.X + radius - CollisionEpsilon) * 16));
            int microMinY = Math.Max(blockY * 16,
                (int)Math.Floor((feet + CollisionEpsilon) * 16));
            int microMaxY = Math.Min(blockY * 16 + 15,
                (int)Math.Floor((head - CollisionEpsilon) * 16));
            int microMinZ = Math.Max(blockZ * 16,
                (int)Math.Floor((eye.Z - radius + CollisionEpsilon) * 16));
            int microMaxZ = Math.Min(blockZ * 16 + 15,
                (int)Math.Floor((eye.Z + radius - CollisionEpsilon) * 16));
            if (microMinX > microMaxX || microMinY > microMaxY || microMinZ > microMaxZ)
                continue;

            int localMinX = microMinX - blockX * 16;
            int localMaxX = microMaxX - blockX * 16;
            int localMinY = microMinY - blockY * 16;
            int localMaxY = microMaxY - blockY * 16;
            int localMinZ = microMinZ - blockZ * 16;
            int localMaxZ = microMaxZ - blockZ * 16;

            if (customShape.Length == 64 &&
                CollisionOccupancyMap.IntersectsPackedBox(customShape.Span,
                    localMinX, localMinY, localMinZ,
                    localMaxX, localMaxY, localMaxZ))
                return false;

            var microMin = new Cell(microMinX, microMinY, microMinZ);
            var microMax = new Cell(microMaxX, microMaxY, microMaxZ);
            if (microVoxelOccupancy.IntersectsOccupiedBox(microMin, microMax) ||
                compressedMicroVoxelIntersects?.Invoke(microMin, microMax) == true)
                return false;
        }

        return true;
    }

    private static double GetCoordinate(PlayerPosition position, Axis axis) => axis switch
    {
        Axis.X => position.X,
        Axis.Y => position.Y,
        _ => position.Z
    };

    private static double GetMinimum(PlayerCollisionBounds bounds, Axis axis) => axis switch
    {
        Axis.X => bounds.MinX,
        Axis.Y => bounds.MinY,
        _ => bounds.MinZ
    };

    private static double GetMaximum(PlayerCollisionBounds bounds, Axis axis) => axis switch
    {
        Axis.X => bounds.MaxX,
        Axis.Y => bounds.MaxY,
        _ => bounds.MaxZ
    };

    private static PlayerPosition WithCoordinate(PlayerPosition position, Axis axis, double value) => axis switch
    {
        Axis.X => position with { X = value },
        Axis.Y => position with { Y = value },
        _ => position with { Z = value }
    };

    private enum Axis { X, Y, Z }
}
