using VoxelForge.Native.Engine.World;

namespace VoxelForge.Native;

internal static class NewEngineFoundationDiagnostics
{
    public static void RunAll()
    {
        SignedChunkAddressing();
        RevisionedBatchEdits();
        SnapshotIsolation();
        RevisionTombstones();
        ConcurrentWrites();
    }

    private static void SignedChunkAddressing()
    {
        VoxelChunkAddress negative = WorldCoordinates.GetChunkAddress(-1, -16, -17);
        Check(negative.Chunk == new ChunkCoordinate(-1, -1, -2), "Negative chunk coordinates used truncating division.");
        Check(negative.LocalX == 15 && negative.LocalY == 0 && negative.LocalZ == 15, "Negative local coordinates are incorrect.");

        VoxelChunkAddress minimum = WorldCoordinates.GetChunkAddress(int.MinValue, int.MinValue, int.MinValue);
        VoxelChunkAddress maximum = WorldCoordinates.GetChunkAddress(int.MaxValue, int.MaxValue, int.MaxValue);
        Check(minimum.Chunk == new ChunkCoordinate(-134217728, -134217728, -134217728), "Minimum signed coordinates overflowed.");
        Check(maximum.Chunk == new ChunkCoordinate(134217727, 134217727, 134217727), "Maximum signed coordinates overflowed.");
        Check(minimum.LocalX == 0 && minimum.LocalY == 0 && minimum.LocalZ == 0, "Minimum boundary locals are incorrect.");
        Check(maximum.LocalX == 15 && maximum.LocalY == 15 && maximum.LocalZ == 15, "Maximum boundary locals are incorrect.");
    }

    private static void RevisionedBatchEdits()
    {
        var world = new VoxelWorldStore();
        WorldChangeSet first = world.ApplyEdits(
        [
            new VoxelEdit(15, 0, 0, 1),
            new VoxelEdit(16, 0, 0, 2),
            new VoxelEdit(-1, 0, 0, 3),
            new VoxelEdit(-16, 0, 0, 4)
        ]);

        Check(first.Changed && first.ChangedVoxelCount == 4, "Initial batch did not apply all distinct edits.");
        Check(first.ChangedChunks.Count == 3, "A batch did not coalesce revisions by owning chunk.");
        Check(first.ChangedChunks.All(item => item.Revision == 1), "A chunk revision did not increment once per batch.");
        Check(world.WorldRevision == 1, "World revision did not increment once per committed batch.");
        Check(world.GetVoxel(15, 0, 0) == 1 && world.GetVoxel(16, 0, 0) == 2, "Chunk-boundary reads returned the wrong material.");

        WorldChangeSet duplicate = world.ApplyEdits(
        [
            new VoxelEdit(15, 0, 0, 5),
            new VoxelEdit(15, 0, 0, 7)
        ]);
        Check(duplicate.ChangedVoxelCount == 1 && world.GetVoxel(15, 0, 0) == 7, "Batch writes did not use last-write-wins semantics.");
        Check(duplicate.ChangedChunks.Count == 1 && duplicate.ChangedChunks[0].Revision == 2, "Duplicate writes incremented a chunk revision more than once.");

        WorldChangeSet noOp = world.SetVoxel(15, 0, 0, 7);
        Check(!noOp.Changed && world.WorldRevision == 2, "A no-op edit changed the world revision.");
    }

    private static void SnapshotIsolation()
    {
        var world = new VoxelWorldStore();
        world.SetVoxel(2, 3, 4, 9);
        VoxelChunkSnapshot snapshot = world.CaptureSnapshot(new ChunkCoordinate(0, 0, 0));
        Check(snapshot.HasData && snapshot.GetVoxel(2, 3, 4) == 9, "Snapshot did not capture voxel data.");
        Check(world.IsCurrent(snapshot), "Fresh snapshot was rejected.");

        ushort[] copy = snapshot.CopyVoxels();
        Array.Clear(copy, 0, copy.Length);
        Check(snapshot.GetVoxel(2, 3, 4) == 9, "Mutating a copied snapshot changed its source.");

        world.SetVoxel(2, 3, 4, 10);
        Check(snapshot.GetVoxel(2, 3, 4) == 9, "A later world edit mutated a captured snapshot.");
        Check(!world.IsCurrent(snapshot), "A stale snapshot was accepted after an edit.");

        IReadOnlyList<VoxelChunkSnapshot> snapshots = world.CaptureSnapshots(
        [
            new ChunkCoordinate(1, 0, 0),
            new ChunkCoordinate(0, 0, 0),
            new ChunkCoordinate(1, 0, 0)
        ]);
        Check(snapshots.Count == 2, "Snapshot capture did not remove duplicate chunk coordinates.");
        Check(snapshots[0].Coordinate == new ChunkCoordinate(0, 0, 0), "Snapshot capture order is not deterministic.");
    }

    private static void RevisionTombstones()
    {
        var world = new VoxelWorldStore();
        ChunkCoordinate coordinate = new(0, 0, 0);
        world.SetVoxel(1, 1, 1, 3);
        world.SetVoxel(1, 1, 1, 0);

        VoxelChunkSnapshot empty = world.CaptureSnapshot(coordinate);
        Check(!empty.HasData && empty.Revision == 2, "An emptied chunk lost its revision.");
        Check(world.IsCurrent(empty), "Current empty-chunk snapshot was rejected.");
        Check(world.MaterializedChunkCount == 0, "An empty chunk remained allocated.");

        world.SetVoxel(1, 1, 1, 4);
        Check(!world.IsCurrent(empty), "Recreated chunk reused an old revision.");
        Check(world.GetChunkRevision(coordinate) == 3, "Chunk revision did not survive empty removal.");
    }

    private static void ConcurrentWrites()
    {
        var world = new VoxelWorldStore();
        Parallel.For(0, 1024, index =>
        {
            int x = index % 16;
            int y = (index / 16) % 16;
            int z = index / 256;
            world.SetVoxel(x, y, z, checked((ushort)(index + 1)));
        });

        Check(world.MaterializedChunkCount == 1, "Concurrent writes created duplicate chunk owners.");
        Check(world.WorldRevision == 1024, "Concurrent commits lost a world revision.");
        Check(world.GetChunkRevision(new ChunkCoordinate(0, 0, 0)) == 1024, "Concurrent commits lost a chunk revision.");
        Check(world.GetVoxel(15, 15, 3) == 1024, "Concurrent writes lost voxel data.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
