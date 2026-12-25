namespace VoxelForge.Native;

/// <summary>
/// Shared occupancy-halo addressing and conservative parent-volume occlusion
/// rules for chunk meshing and grouped-microvoxel ray submission.
/// </summary>
internal static class ChunkOccupancyRules
{
    private const int HaloEdge = 18;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static bool IsOccupied(ReadOnlySpan<byte> occupancy, int x, int y, int z)
    {
        int ix = x + 1, iy = y + 1, iz = z + 1;
        if ((uint)ix >= HaloEdge || (uint)iy >= HaloEdge || (uint)iz >= HaloEdge)
            return false;
        return occupancy[ix + HaloEdge * (iy + HaloEdge * iz)] != 0;
    }

    /// <summary>
    /// A grouped 16³ microvoxel parent can be omitted only when all six
    /// neighboring parent blocks are occupied. A missing/partial neighbor
    /// keeps the ray volume eligible for submission.
    /// </summary>
    public static bool IsParentVolumeFullyOccluded(
        ReadOnlySpan<byte> occupancy, int x, int y, int z) =>
        IsOccupied(occupancy, x + 1, y, z) &&
        IsOccupied(occupancy, x - 1, y, z) &&
        IsOccupied(occupancy, x, y + 1, z) &&
        IsOccupied(occupancy, x, y - 1, z) &&
        IsOccupied(occupancy, x, y, z + 1) &&
        IsOccupied(occupancy, x, y, z - 1);
}
