using VoxelForge.Engine.World;

namespace VoxelForge.Native;

internal static class NewEngineRegionDiagnostics
{
    public static void RunAll()
    {
        SignedRegionAddressing();
        RegionSnapshotStaleness();
        RegionSnapshotsAreSparse();
    }

    private static void SignedRegionAddressing()
    {
        Check(WorldRegionCoordinate.FromChunk(new ChunkCoordinate(1, 1, 1)) == new WorldRegionCoordinate(0, 0, 0),
            "Positive chunk region mapping is incorrect.");
        Check(WorldRegionCoordinate.FromChunk(new ChunkCoordinate(2, 0, 0)) == new WorldRegionCoordinate(1, 0, 0),
            "Positive region boundary mapping is incorrect.");
        Check(WorldRegionCoordinate.FromChunk(new ChunkCoordinate(-1, -2, -3)) == new WorldRegionCoordinate(-1, -1, -2),
            "Negative chunk region mapping used truncating division.");
        Check(WorldRegionCoordinate.ChunkCount == 8, "Model tile bounds are not the intended 2³ chunk extent.");

        ChunkCoordinate[] chunks = new WorldRegionCoordinate(-1, 0, 1).EnumerateChunks().ToArray();
        Check(chunks.Length == 8, "Model tile did not enumerate exactly eight chunks.");
        Check(chunks.Min(chunk => chunk.X) == -2 && chunks.Max(chunk => chunk.X) == -1,
            "Model tile X bounds are incorrect.");
    }

    private static void RegionSnapshotStaleness()
    {
        var world = new VoxelWorldStore();
        WorldRegionCoordinate region = new(0, 0, 0);
        world.SetVoxel(31, 1, 1, 5);
        WorldRegionSnapshot snapshot = world.CaptureRegionSnapshot(region);
        Check(snapshot.HasData && snapshot.MaterializedChunkCount == 1, "Region snapshot omitted populated chunks.");
        Check(world.IsCurrent(snapshot), "Fresh region snapshot was rejected.");

        world.SetVoxel(32, 1, 1, 6);
        Check(world.IsCurrent(snapshot), "An edit in a neighboring model tile incorrectly invalidated this region.");

        world.SetVoxel(15, 1, 1, 7);
        Check(!world.IsCurrent(snapshot), "An edit inside the model tile did not invalidate its snapshot.");
    }

    private static void RegionSnapshotsAreSparse()
    {
        var world = new VoxelWorldStore();
        world.SetVoxel(0, 0, 0, 1);
        world.SetMicroVoxelRegion(new MicroVoxelRegionDescriptor(
            501,
            new ChunkCoordinate(1, 0, 0),
            new MicroVoxelBounds(0, 0, 0, 1, 1, 1),
            MicroVoxelEncoding.Uniform,
            uniformMaterialId: 3));

        WorldRegionSnapshot snapshot = world.CaptureRegionSnapshot(new WorldRegionCoordinate(0, 0, 0));
        Check(snapshot.MaterializedChunkCount == 2, "Region snapshot did not include both voxel and microvoxel chunks.");
        Check(snapshot.Chunks.Any(chunk => chunk.MicroVoxelRegions.Count == 1),
            "Region snapshot omitted a microvoxel-only chunk.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
