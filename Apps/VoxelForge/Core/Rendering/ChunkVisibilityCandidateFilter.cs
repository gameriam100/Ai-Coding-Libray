namespace VoxelForge.Native;

internal static class ChunkVisibilityCandidateFilter
{
    public static int GetCandidateRadius(int renderDistanceChunks) =>
        checked(Math.Max(0, renderDistanceChunks) + 2);

    public static bool ContainsOffset(long dx, long dy, long dz, int candidateRadiusChunks)
    {
        long radiusSquared = (long)candidateRadiusChunks * candidateRadiusChunks;
        return dx * dx + dy * dy + dz * dz <= radiusSquared;
    }
}
