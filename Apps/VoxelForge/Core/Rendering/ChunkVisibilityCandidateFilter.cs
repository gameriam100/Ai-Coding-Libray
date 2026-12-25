namespace VoxelForge.Native;

internal readonly record struct RenderChunkKeyBounds(
    int MinX, int MinY, int MinZ,
    int MaxX, int MaxY, int MaxZ);

internal readonly record struct CompressedRegionSeamOffsets(
    int MinX, int MaxX, int MinY, int MaxY, int MinZ, int MaxZ);

internal static class ChunkVisibilityCandidateFilter
{
    /// <summary>
    /// Returns the one-chunk halo directions touched by compressed-region
    /// bounds on each face of a render chunk. The other two axes use true range
    /// overlap, so partial face coverage still marks the adjacent chunk.
    /// </summary>
    public static CompressedRegionSeamOffsets GetCompressedRegionSeamOffsets(
        IReadOnlyList<MicroVoxelRegionBounds> regions,
        MicroVoxelRegionBounds chunk)
    {
        ArgumentNullException.ThrowIfNull(regions);
        if (regions.Count == 0)
            return default;

        static bool Overlaps(long minA, long maxA, long minB, long maxB) =>
            minA <= maxB && maxA >= minB;

        bool TouchesX(long x) => regions.Any(region =>
            region.MinX <= x && region.MaxX >= x &&
            Overlaps(region.MinY, region.MaxY, chunk.MinY, chunk.MaxY) &&
            Overlaps(region.MinZ, region.MaxZ, chunk.MinZ, chunk.MaxZ));
        bool TouchesY(long y) => regions.Any(region =>
            region.MinY <= y && region.MaxY >= y &&
            Overlaps(region.MinX, region.MaxX, chunk.MinX, chunk.MaxX) &&
            Overlaps(region.MinZ, region.MaxZ, chunk.MinZ, chunk.MaxZ));
        bool TouchesZ(long z) => regions.Any(region =>
            region.MinZ <= z && region.MaxZ >= z &&
            Overlaps(region.MinX, region.MaxX, chunk.MinX, chunk.MaxX) &&
            Overlaps(region.MinY, region.MaxY, chunk.MinY, chunk.MaxY));

        return new CompressedRegionSeamOffsets(
            TouchesX(chunk.MinX) ? -1 : 0,
            TouchesX(chunk.MaxX) ? 1 : 0,
            TouchesY(chunk.MinY) ? -1 : 0,
            TouchesY(chunk.MaxY) ? 1 : 0,
            TouchesZ(chunk.MinZ) ? -1 : 0,
            TouchesZ(chunk.MaxZ) ? 1 : 0);
    }

    public static int GetCandidateRadius(int renderDistanceChunks) =>
        checked(Math.Max(0, renderDistanceChunks) + 2);

    /// <summary>
    /// Intersects a compressed microvoxel descriptor's render-chunk bounds with
    /// a camera-centred streaming window before any chunk keys are enumerated.
    /// The returned cuboid is a conservative bound; callers still apply the
    /// circular horizontal range predicate to each yielded chunk.
    /// </summary>
    public static bool TryGetClippedMicroChunkBounds(
        MicroVoxelRegionBounds microBounds,
        int cameraChunkX,
        int cameraChunkY,
        int cameraChunkZ,
        int horizontalRadiusChunks,
        int verticalRadiusChunks,
        out RenderChunkKeyBounds chunkBounds)
    {
        microBounds.Validate();
        chunkBounds = default;
        if (verticalRadiusChunks < 0)
            return false;

        const int microRenderChunkEdge = 256; // 16 block cells × 16 microcells.
        long horizontalRadius = Math.Abs((long)horizontalRadiusChunks);
        long verticalRadius = verticalRadiusChunks;

        long minX = Math.Max(FloorDivide(microBounds.MinX, microRenderChunkEdge),
            (long)cameraChunkX - horizontalRadius);
        long maxX = Math.Min(FloorDivide(microBounds.MaxX, microRenderChunkEdge),
            (long)cameraChunkX + horizontalRadius);
        long minY = Math.Max(FloorDivide(microBounds.MinY, microRenderChunkEdge),
            (long)cameraChunkY - verticalRadius);
        long maxY = Math.Min(FloorDivide(microBounds.MaxY, microRenderChunkEdge),
            (long)cameraChunkY + verticalRadius);
        long minZ = Math.Max(FloorDivide(microBounds.MinZ, microRenderChunkEdge),
            (long)cameraChunkZ - horizontalRadius);
        long maxZ = Math.Min(FloorDivide(microBounds.MaxZ, microRenderChunkEdge),
            (long)cameraChunkZ + horizontalRadius);

        if (minX > maxX || minY > maxY || minZ > maxZ)
            return false;

        // The descriptor coordinates are ints, so their chunk coordinates fit
        // in int even when the camera window extends beyond either int extreme.
        chunkBounds = new RenderChunkKeyBounds(
            checked((int)minX), checked((int)minY), checked((int)minZ),
            checked((int)maxX), checked((int)maxY), checked((int)maxZ));
        return true;
    }

    private static long FloorDivide(long value, int divisor)
    {
        long quotient = value / divisor;
        long remainder = value % divisor;
        return remainder < 0 ? quotient - 1L : quotient;
    }

    public static bool IsWithinRenderRange(
        long dx,
        long dy,
        long dz,
        int horizontalRadiusChunks,
        int verticalRadiusChunks)
    {
        // Keep the original radius semantics for negative values while widening
        // before negation so int.MinValue is also representable.
        long horizontalRadius = Math.Abs((long)horizontalRadiusChunks);
        long verticalRadius = verticalRadiusChunks;
        if (dy < -verticalRadius || dy > verticalRadius ||
            dx < -horizontalRadius || dx > horizontalRadius ||
            dz < -horizontalRadius || dz > horizontalRadius)
            return false;

        // Bound the deltas before squaring; differences between int coordinates
        // can be larger than sqrt(long.MaxValue) and overflow a direct sum.
        long remainingSquared = horizontalRadius * horizontalRadius;
        long dxSquared = dx * dx;
        if (dxSquared > remainingSquared) return false;
        remainingSquared -= dxSquared;
        return dz * dz <= remainingSquared;
    }

    public static bool ContainsOffset(long dx, long dy, long dz, int candidateRadiusChunks)
    {
        long radius = Math.Max(0, candidateRadiusChunks);
        // Bound each coordinate before squaring. Offsets between opposite int
        // chunk-coordinate extremes can exceed sqrt(long.MaxValue), so directly
        // summing their squares can overflow and admit distant chunks as candidates.
        if (dx < -radius || dx > radius ||
            dy < -radius || dy > radius ||
            dz < -radius || dz > radius)
            return false;

        long remainingSquared = radius * radius;
        long dxSquared = dx * dx;
        if (dxSquared > remainingSquared) return false;
        remainingSquared -= dxSquared;

        long dySquared = dy * dy;
        if (dySquared > remainingSquared) return false;
        remainingSquared -= dySquared;

        return dz * dz <= remainingSquared;
    }
}
