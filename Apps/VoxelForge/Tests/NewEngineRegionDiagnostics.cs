using VoxelForge.Engine.World;
using EngineMicroVoxelBounds = VoxelForge.Engine.World.MicroVoxelBounds;
using EngineMicroVoxelEncoding = VoxelForge.Engine.World.MicroVoxelEncoding;
using EngineMicroVoxelRegionDescriptor = VoxelForge.Engine.World.MicroVoxelRegionDescriptor;

namespace VoxelForge.Native;

internal static class NewEngineRegionDiagnostics
{
    public static void RunAll()
    {
        SignedRegionAddressing();
        RegionSnapshotStaleness();
        RegionSnapshotsAreSparse();
        ChunkBoundaryDependencies();
        ModelTileBoundarySnapshots();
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

        world.SetVoxel(48, 1, 1, 6);
        Check(world.IsCurrent(snapshot), "A non-adjacent model tile edit incorrectly invalidated this region.");

        world.SetVoxel(32, 1, 1, 7);
        Check(!world.IsCurrent(snapshot), "A chunk-boundary edit did not invalidate the adjacent model tile.");
    }

    private static void RegionSnapshotsAreSparse()
    {
        var world = new VoxelWorldStore();
        world.SetVoxel(0, 0, 0, 1);
        world.SetMicroVoxelRegion(new EngineMicroVoxelRegionDescriptor(
            501,
            new ChunkCoordinate(1, 0, 0),
            new EngineMicroVoxelBounds(0, 0, 0, 1, 1, 1),
            EngineMicroVoxelEncoding.Uniform,
            uniformMaterialId: 3));

        WorldRegionSnapshot snapshot = world.CaptureRegionSnapshot(new WorldRegionCoordinate(0, 0, 0));
        Check(snapshot.MaterializedChunkCount == 2, "Region snapshot did not include both voxel and microvoxel chunks.");
        Check(snapshot.Chunks.Any(chunk => chunk.MicroVoxelRegions.Count == 1),
            "Region snapshot omitted a microvoxel-only chunk.");
    }

    private static void ChunkBoundaryDependencies()
    {
        var world = new VoxelWorldStore();
        WorldChangeSet change = world.SetVoxel(15, 0, 0, 8);
        Check(change.ChangedChunks.Count == 1, "Boundary edit changed more than one authoritative chunk.");
        Check(change.AffectedChunks.Contains(new ChunkCoordinate(0, 0, 0)) &&
              change.AffectedChunks.Contains(new ChunkCoordinate(1, 0, 0)),
            "Boundary edit did not invalidate the neighboring chunk mesh.");
        Check(change.ChangedRegions.Count == 1, "Same-tile boundary edit invalidated an unrelated model tile.");

        ChunkMeshingSnapshot snapshot = world.CaptureChunkNeighborhood(new ChunkCoordinate(0, 0, 0));
        Check(snapshot.Neighborhood.Count == 27 && world.IsCurrent(snapshot),
            "Chunk mesh snapshot did not capture a complete current 3x3x3 neighborhood.");
        world.SetVoxel(16, 0, 0, 9);
        Check(!world.IsCurrent(snapshot), "A changed boundary neighbor did not stale the dependent mesh snapshot.");

        WorldChangeSet tileEdge = world.SetVoxel(31, 0, 0, 10);
        Check(tileEdge.ChangedRegions.Count == 2,
            "A boundary edit crossing the 2x2x2 tile edge did not invalidate both model tiles.");
    }

    private static void ModelTileBoundarySnapshots()
    {
        var world = new VoxelWorldStore();
        world.SetVoxel(-1, 0, 0, 12);
        WorldRegionSnapshot snapshot = world.CaptureRegionSnapshot(new WorldRegionCoordinate(0, 0, 0));
        Check(snapshot.Chunks.Count == 8 && snapshot.BoundaryChunks.Count == 24,
            "Model tile snapshot did not include its bounded interior and six-face halo.");
        Check(snapshot.BoundaryChunks.Any(chunk =>
            chunk.Coordinate == new ChunkCoordinate(-1, 0, 0) && chunk.HasData),
            "Model tile snapshot omitted occupied boundary-neighbor data.");
        Check(world.IsCurrent(snapshot), "Fresh model tile boundary snapshot was rejected.");

        world.SetVoxel(-2, 0, 0, 13);
        Check(!world.IsCurrent(snapshot),
            "A change in the captured boundary halo did not invalidate model generation.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
