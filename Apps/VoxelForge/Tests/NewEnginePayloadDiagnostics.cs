using VoxelForge.Engine.World;
using EngineMicroVoxelBounds = VoxelForge.Engine.World.MicroVoxelBounds;
using EngineMicroVoxelEncoding = VoxelForge.Engine.World.MicroVoxelEncoding;
using EngineMicroVoxelRegionDescriptor = VoxelForge.Engine.World.MicroVoxelRegionDescriptor;

namespace VoxelForge.Native;

internal static class NewEnginePayloadDiagnostics
{
    public static void RunAll()
    {
        CustomShapeRoundTrip();
        UniformMicroVoxelRoundTrip();
        RepeatedMicroVoxelRoundTrip();
        MicroVoxelEditRevisions();
        SignedMicroVoxelAddressing();
    }

    private static void CustomShapeRoundTrip()
    {
        var world = new VoxelWorldStore();
        var occupancy = new byte[CustomShapeDescriptor.OccupancyByteCount];
        var materialIndices = new byte[CustomShapeDescriptor.CellCount];
        const int x = 2;
        const int y = 3;
        const int z = 4;
        int index = x + 16 * (z + 16 * y);
        occupancy[index >> 3] |= (byte)(1 << (index & 7));
        materialIndices[index] = 1;

        var shape = new CustomShapeDescriptor(101, occupancy, materialIndices, [12, 18]);
        Check(shape.OccupiedCellCount == 1, "Custom shape occupancy count is incorrect.");
        Check(shape.IsOccupied(x, y, z), "Custom shape occupied cell was lost.");
        Check(shape.GetMaterial(x, y, z, 9) == 18, "Custom shape per-cell material was not resolved.");
        Check(shape.GetMaterial(0, 0, 0, 9) == 0, "Empty custom shape cell returned a material.");

        world.RegisterShapeDescriptor(shape);
        WorldChangeSet change = world.SetCell(4, 5, 6, VoxelCell.Custom(9, 101));
        Check(change.Changed && change.ChangedVoxelCount == 1, "Custom shape cell edit did not commit.");
        VoxelChunkSnapshot snapshot = world.CaptureSnapshot(new ChunkCoordinate(0, 0, 0));
        Check(snapshot.GetCell(4, 5, 6).Kind == VoxelCellKind.CustomShape, "Snapshot lost custom shape cell kind.");
        Check(snapshot.CustomShapes.Count == 1 && snapshot.CustomShapes[0].Id == 101, "Snapshot omitted its referenced shape descriptor.");
        Check(snapshot.CustomShapes[0].GetMaterial(x, y, z, snapshot.GetVoxel(4, 5, 6)) == 18,
            "Snapshot custom shape material data changed.");
        Check(world.IsCurrent(snapshot), "Fresh custom shape snapshot was rejected.");
    }

    private static void UniformMicroVoxelRoundTrip()
    {
        var world = new VoxelWorldStore();
        ChunkCoordinate owner = new(0, 0, 0);
        var descriptor = new EngineMicroVoxelRegionDescriptor(
            201, owner,
            new EngineMicroVoxelBounds(0, 0, 0, 15, 15, 15),
            EngineMicroVoxelEncoding.Uniform,
            uniformMaterialId: 7);

        WorldChangeSet change = world.SetMicroVoxelRegion(descriptor);
        Check(change.Changed && change.ChangedChunks.Count == 1, "Uniform microvoxel region did not advance its chunk.");
        Check(world.GetMicroVoxel(1, 2, 3) == 7, "Uniform microvoxel lookup failed.");
        VoxelChunkSnapshot snapshot = world.CaptureSnapshot(owner);
        Check(snapshot.HasData && snapshot.MicroVoxelRegions.Count == 1, "Snapshot omitted a uniform microvoxel descriptor.");
        Check(snapshot.GetMicroVoxel(1, 2, 3) == 7, "Snapshot uniform microvoxel lookup failed.");
        Check(world.IsCurrent(snapshot), "Fresh microvoxel snapshot was rejected.");
    }

    private static void RepeatedMicroVoxelRoundTrip()
    {
        var world = new VoxelWorldStore();
        ulong occupancy = 1UL;
        var descriptor = new EngineMicroVoxelRegionDescriptor(
            202, new ChunkCoordinate(0, 0, 0),
            new EngineMicroVoxelBounds(0, 0, 0, 7, 0, 0),
            EngineMicroVoxelEncoding.RepeatedPattern,
            patternSizeX: 2,
            patternSizeY: 1,
            patternSizeZ: 1,
            occupancy: [occupancy],
            materials: [4, 0]);

        world.SetMicroVoxelRegion(descriptor);
        Check(world.GetMicroVoxel(0, 0, 0) == 4, "Repeated microvoxel pattern occupied cell was lost.");
        Check(world.GetMicroVoxel(1, 0, 0) == 0, "Repeated microvoxel pattern empty cell became occupied.");
        Check(world.GetMicroVoxel(2, 0, 0) == 4, "Repeated microvoxel pattern did not repeat.");
        Check(world.GetMicroVoxel(7, 0, 0) == 0, "Repeated microvoxel pattern bounds were not enforced.");
    }

    private static void MicroVoxelEditRevisions()
    {
        var world = new VoxelWorldStore();
        ChunkCoordinate owner = new(1, 0, -1);
        var first = new EngineMicroVoxelRegionDescriptor(
            301, owner,
            new EngineMicroVoxelBounds(0, 0, 0, 15, 15, 15),
            EngineMicroVoxelEncoding.Uniform,
            uniformMaterialId: 3);

        world.SetMicroVoxelRegion(first);
        VoxelChunkSnapshot before = world.CaptureSnapshot(owner);
        var replacement = new EngineMicroVoxelRegionDescriptor(
            301, owner,
            new EngineMicroVoxelBounds(16, 0, 0, 31, 15, 15),
            EngineMicroVoxelEncoding.Uniform,
            uniformMaterialId: 5);
        world.SetMicroVoxelRegion(replacement);

        Check(!world.IsCurrent(before), "Replacing a microvoxel descriptor failed to stale the old snapshot.");
        Check(world.GetMicroVoxel(272, 1, -255) == 5, "Signed chunk-local microvoxel addressing failed.");
        WorldChangeSet removal = world.RemoveMicroVoxelRegion(owner, 301);
        Check(removal.Changed && removal.ChangedChunks.Count == 1, "Removing a microvoxel region did not update revisions.");
        Check(world.CaptureSnapshot(owner).MicroVoxelRegions.Count == 0, "Removed microvoxel descriptor remained in snapshots.");
    }

    private static void SignedMicroVoxelAddressing()
    {
        var world = new VoxelWorldStore();
        ChunkCoordinate owner = new(-1, 0, -1);
        world.SetMicroVoxelRegion(new EngineMicroVoxelRegionDescriptor(
            401, owner,
            new EngineMicroVoxelBounds(255, 0, 255, 255, 0, 255),
            EngineMicroVoxelEncoding.Uniform,
            uniformMaterialId: 11));

        Check(world.GetMicroVoxel(-1, 0, -1) == 11, "Negative microvoxel coordinates did not map to the correct chunk.");
        Check(world.GetMicroVoxel(0, 0, -1) == 0, "Microvoxel lookup crossed a chunk boundary.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
