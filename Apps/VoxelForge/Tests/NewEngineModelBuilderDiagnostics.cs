using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.World;
using EngineMicroVoxelBounds = VoxelForge.Engine.World.MicroVoxelBounds;
using EngineMicroVoxelEncoding = VoxelForge.Engine.World.MicroVoxelEncoding;
using EngineMicroVoxelRegionDescriptor = VoxelForge.Engine.World.MicroVoxelRegionDescriptor;

namespace VoxelForge.Native;

internal static class NewEngineModelBuilderDiagnostics
{
    public static void RunAll()
    {
        SingleBlockProducesSixFaces();
        AdjacentBlocksRemoveSharedFaces();
        NeighborChunksRemoveSharedFaces();
        AdjacentModelTilesUseBoundaryData();
        EmptyTileProducesNoGeometry();
        UnsupportedPayloadsFailExplicitly();
    }

    private static void SingleBlockProducesSixFaces()
    {
        var world = new VoxelWorldStore();
        world.SetVoxel(0, 0, 0, 9);
        RegionModelGeometry mesh = Build(world, new WorldRegionCoordinate(0, 0, 0));

        Check(mesh.VertexCount == 24 && mesh.TriangleCount == 12, "One cube did not produce six quad faces.");
        Check(mesh.TriangleMaterials.Span.ToArray().All(material => material == 9),
            "Far mesh did not preserve the block material.");
    }

    private static void AdjacentBlocksRemoveSharedFaces()
    {
        var world = new VoxelWorldStore();
        world.ApplyEdits(
        [
            new VoxelEdit(0, 0, 0, 2),
            new VoxelEdit(1, 0, 0, 3)
        ]);
        RegionModelGeometry mesh = Build(world, new WorldRegionCoordinate(0, 0, 0));
        Check(mesh.TriangleCount == 20, "Adjacent blocks retained their shared interior faces.");
    }

    private static void NeighborChunksRemoveSharedFaces()
    {
        var world = new VoxelWorldStore();
        world.ApplyEdits(
        [
            new VoxelEdit(15, 0, 0, 2),
            new VoxelEdit(16, 0, 0, 3)
        ]);
        RegionModelGeometry mesh = Build(world, new WorldRegionCoordinate(0, 0, 0));
        Check(mesh.TriangleCount == 20, "Adjacent chunks retained their shared boundary faces.");
    }

    private static void AdjacentModelTilesUseBoundaryData()
    {
        var world = new VoxelWorldStore();
        world.ApplyEdits(
        [
            new VoxelEdit(31, 0, 0, 2),
            new VoxelEdit(32, 0, 0, 3)
        ]);

        RegionModelGeometry left = Build(world, new WorldRegionCoordinate(0, 0, 0));
        RegionModelGeometry right = Build(world, new WorldRegionCoordinate(1, 0, 0));
        Check(left.TriangleCount == 10 && right.TriangleCount == 10,
            "Adjacent model tiles did not use their boundary snapshots to remove internal faces.");
    }

    private static void EmptyTileProducesNoGeometry()
    {
        var world = new VoxelWorldStore();
        RegionModelGeometry mesh = Build(world, new WorldRegionCoordinate(0, 0, 0));
        Check(mesh.IsEmpty && mesh.TriangleCount == 0, "Empty model tile produced geometry.");
    }

    private static void UnsupportedPayloadsFailExplicitly()
    {
        var world = new VoxelWorldStore();
        byte[] occupancy = new byte[CustomShapeDescriptor.OccupancyByteCount];
        occupancy[0] = 1;
        world.RegisterShapeDescriptor(new CustomShapeDescriptor(901, occupancy));
        world.SetCell(0, 0, 0, VoxelCell.Custom(1, 901));

        bool threw = false;
        try { _ = Build(world, new WorldRegionCoordinate(0, 0, 0)); }
        catch (NotSupportedException) { threw = true; }
        Check(threw, "Unsupported custom shapes were silently omitted from far geometry.");

        var microWorld = new VoxelWorldStore();
        microWorld.SetMicroVoxelRegion(new EngineMicroVoxelRegionDescriptor(
            902, new ChunkCoordinate(0, 0, 0),
            new EngineMicroVoxelBounds(0, 0, 0, 1, 1, 1),
            EngineMicroVoxelEncoding.Uniform, 2));
        threw = false;
        try { _ = Build(microWorld, new WorldRegionCoordinate(0, 0, 0)); }
        catch (NotSupportedException) { threw = true; }
        Check(threw, "Unsupported microvoxels were silently omitted from far geometry.");
    }

    private static RegionModelGeometry Build(VoxelWorldStore world, WorldRegionCoordinate region) =>
        new VoxelRegionModelBuilder().Build(world.CaptureRegionSnapshot(region), CancellationToken.None);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
