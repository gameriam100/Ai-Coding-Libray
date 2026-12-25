namespace VoxelForge.Native;

/// <summary>
/// Maintains the atomic 16³ collision maps used by the background player
/// simulation as derived projections of the canonical hierarchical world.
/// The world query is performed by the editor/mutation owner, never by the
/// movement worker, so lazy backing-store hydration stays on the owning thread.
/// </summary>
internal static class HierarchicalVoxelCollisionProjection
{
    public static bool Synchronize(
        HierarchicalVoxelWorldStore world,
        VoxelResolution resolution,
        int x,
        int y,
        int z,
        CollisionOccupancyMap projection,
        out ushort materialId)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(projection);

        bool occupied = world.TryGetMaterial(resolution, x, y, z, out materialId);
        var cell = new Cell(x, y, z);
        if (occupied)
            projection.SetOccupied(cell);
        else
            projection.ClearOccupied(cell);
        return occupied;
    }
}
