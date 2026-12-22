namespace VoxelForge.Native;

internal static class RayVoxelChunkDataDiagnostics
{
    public static void RunAll()
    {
        VerifyCubeShape();
        VerifyCustomShapeMaterials();
        VerifyChunkShapeSharing();
        VerifyInvalidInput();
    }

    private static void VerifyCubeShape()
    {
        RayVoxelShape cube = RayVoxelShape.CreateCube();
        Require(!cube.IsEmpty, "A cube shape must not be empty.");
        Require(cube.OccupiedVoxelCount == RayVoxelShape.VoxelCount,
            "A cube must occupy all 4,096 voxels.");
        Require(cube.GetVoxel(0, 0, 0) != 0 && cube.GetVoxel(15, 15, 15) != 0,
            "Cube boundary voxels must be occupied.");
        Require(cube.GetVoxel(-1, 0, 0) == 0 && cube.GetVoxel(16, 0, 0) == 0,
            "Out-of-range shape reads must be empty.");
    }

    private static void VerifyCustomShapeMaterials()
    {
        var occupancy = new bool[RayVoxelShape.VoxelCount];
        var materials = new byte[RayVoxelShape.VoxelCount];
        occupancy[0] = true;
        occupancy[RayVoxelShape.VoxelCount - 1] = true;
        materials[0] = 0;
        materials[^1] = byte.MaxValue;

        var shape = new RayVoxelShape(occupancy, materials);
        Require(shape.OccupiedVoxelCount == 2, "Custom shape occupancy count is incorrect.");
        Require(shape.GetVoxel(0, 0, 0) == 1,
            "Material zero must be remapped because zero means empty.");
        Require(shape.GetVoxel(15, 15, 15) == byte.MaxValue,
            "Material 255 must remain available for occupied voxels.");
        Require(shape.GetVoxel(1, 0, 0) == 0, "Empty custom voxels must remain zero.");
    }

    private static void VerifyChunkShapeSharing()
    {
        var occupancy = new bool[RayVoxelShape.VoxelCount];
        occupancy[17] = true;
        var builder = new RayVoxelChunkDataBuilder();
        builder.Add("stone", 1, 2, 3, occupancy, palette: 4, sunlight: 200, blockLight: 12);
        builder.Add("stone", 5, 6, 7, occupancy, palette: 4);

        RayVoxelChunkData chunk = builder.Build();
        Require(chunk.Shapes.Length == 1, "Repeated block definitions must share one shape.");
        Require(chunk.Instances.Length == 2, "Both block placements must be retained.");
        Require(chunk.Instances[0].ShapeIndex == chunk.Instances[1].ShapeIndex,
            "Repeated block placements must reference the shared shape.");
        Require(chunk.Instances[0].X == 1 && chunk.Instances[0].Y == 2 && chunk.Instances[0].Z == 3,
            "Chunk-local instance coordinates were not preserved.");
        Require(chunk.Instances[0].Palette == 4 && chunk.Instances[0].Sunlight == 200 &&
            chunk.Instances[0].BlockLight == 12, "Instance attributes were not preserved.");
        Require(chunk.Instances[1].X == 5 && chunk.Instances[1].Y == 6 && chunk.Instances[1].Z == 7,
            "Second instance coordinates were not preserved.");
    }

    private static void VerifyInvalidInput()
    {
        var builder = new RayVoxelChunkDataBuilder();
        var occupancy = new bool[RayVoxelShape.VoxelCount];
        ExpectThrows<ArgumentException>(() => new RayVoxelShape(new bool[8]));
        ExpectThrows<ArgumentOutOfRangeException>(() => builder.Add("stone", 256, 0, 0, occupancy));
        ExpectThrows<ArgumentException>(() =>
            new RayVoxelChunkData(Array.Empty<RayVoxelShape>(), [new RayVoxelInstance(0, 0, 0, 0, 0, 0, 0, 0)]));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void ExpectThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}
