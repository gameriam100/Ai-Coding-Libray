namespace VoxelForge.Native;

internal static class ChunkVisibilityCandidateFilter
{
    public static int GetCandidateRadius(int renderDistanceChunks) =>
        checked(Math.Max(0, renderDistanceChunks) + 2);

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
