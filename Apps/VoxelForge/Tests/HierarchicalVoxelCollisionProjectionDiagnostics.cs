namespace VoxelForge.Native;

internal static class HierarchicalVoxelCollisionProjectionDiagnostics
{
    public static void RunAll()
    {
        var world = new HierarchicalVoxelWorldStore((_, _, _) => { });
        var wholeBlocks = new CollisionOccupancyMap();
        var microVoxels = new CollisionOccupancyMap();

        if (HierarchicalVoxelCollisionProjection.Synchronize(
            world, VoxelResolution.WholeBlock, -17, 4, -33,
            wholeBlocks, out ushort material) || material != 0 ||
            wholeBlocks.IsOccupied(new Cell(-17, 4, -33)))
            throw new InvalidOperationException("An empty canonical block cell must clear its collision projection.");

        world.SetVoxel(VoxelResolution.WholeBlock, -17, 4, -33, 71);
        if (!HierarchicalVoxelCollisionProjection.Synchronize(
            world, VoxelResolution.WholeBlock, -17, 4, -33,
            wholeBlocks, out material) || material != 71 ||
            !wholeBlocks.IsOccupied(new Cell(-17, 4, -33)))
            throw new InvalidOperationException("A canonical block placement was not projected into player collision.");

        world.SetVoxel(VoxelResolution.WholeBlock, -17, 4, -33, 72);
        if (!HierarchicalVoxelCollisionProjection.Synchronize(
            world, VoxelResolution.WholeBlock, -17, 4, -33,
            wholeBlocks, out material) || material != 72 ||
            !wholeBlocks.IsOccupied(new Cell(-17, 4, -33)))
            throw new InvalidOperationException("A canonical block material replacement broke collision occupancy.");

        world.SetVoxel(VoxelResolution.MicroVoxel, -17, 4, -33, 91);
        if (!HierarchicalVoxelCollisionProjection.Synchronize(
            world, VoxelResolution.MicroVoxel, -17, 4, -33,
            microVoxels, out material) || material != 91 ||
            !microVoxels.IsOccupied(new Cell(-17, 4, -33)))
            throw new InvalidOperationException("A canonical microvoxel placement was not projected into player collision.");
        if (!wholeBlocks.IsOccupied(new Cell(-17, 4, -33)))
            throw new InvalidOperationException("The microvoxel projection changed the whole-block collision layer.");

        world.SetVoxel(VoxelResolution.MicroVoxel, -17, 4, -33, 0);
        if (HierarchicalVoxelCollisionProjection.Synchronize(
            world, VoxelResolution.MicroVoxel, -17, 4, -33,
            microVoxels, out material) || material != 0 ||
            microVoxels.IsOccupied(new Cell(-17, 4, -33)))
            throw new InvalidOperationException("A canonical microvoxel removal left stale player collision.");

        world.SetVoxel(VoxelResolution.WholeBlock, -17, 4, -33, 0);
        if (HierarchicalVoxelCollisionProjection.Synchronize(
            world, VoxelResolution.WholeBlock, -17, 4, -33,
            wholeBlocks, out material) || material != 0 ||
            wholeBlocks.IsOccupied(new Cell(-17, 4, -33)))
            throw new InvalidOperationException("A canonical block removal left stale player collision.");
    }
}
