namespace VoxelForge.Native;

internal static class ChunkVisibilityCandidateFilter
{
    public static int GetCandidateRadius(int renderDistanceChunks) =>
        checked(Math.Max(0, renderDistanceChunks) + 2);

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
