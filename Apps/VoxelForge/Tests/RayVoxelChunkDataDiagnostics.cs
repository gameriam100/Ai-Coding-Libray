namespace VoxelForge.Native;

internal static class RayVoxelChunkDataDiagnostics
{
    public static void RunAll()
    {
        VerifyCubeShape();
        VerifyCustomShapeMaterials();
        VerifyRandomHierarchySummaries();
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
        Require(cube.TwoCellOccupancy.Length == RayVoxelShape.TwoCellCount &&
            cube.EightCellOccupancy.Length == RayVoxelShape.EightCellCount,
            "The DDA payload must contain both coarse occupancy levels.");
        Require(cube.TwoCellOccupancy.Span.ToArray().All(value => value != 0) &&
            cube.EightCellOccupancy.Span.ToArray().All(value => value != 0),
            "A full cube must mark every parent cell occupied.");
        Require(cube.UploadBytes == RayVoxelShape.HierarchyBytes,
            "Shape upload accounting must include fine, 2³, and 8³ textures.");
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

        var shape = new RayVoxelShape(occupancy, materials, ["stone", "gem"]);
        Require(shape.OccupiedVoxelCount == 2, "Custom shape occupancy count is incorrect.");
        Require(shape.GetVoxel(0, 0, 0) == 1,
            "Material zero must be remapped because zero means empty.");
        Require(shape.GetVoxel(15, 15, 15) == byte.MaxValue,
            "Material 255 must remain available for occupied voxels.");
        Require(shape.GetVoxel(1, 0, 0) == 0, "Empty custom voxels must remain zero.");
        Require(shape.TwoCellOccupancy.Span[0] != 0 &&
            shape.EightCellOccupancy.Span[0] != 0,
            "The lower-left boundary voxel must mark its 2³ and 8³ parent cells.");
        Require(shape.TwoCellOccupancy.Span[^1] != 0 &&
            shape.EightCellOccupancy.Span[^1] != 0,
            "The upper-right boundary voxel must mark its 2³ and 8³ parent cells.");
        Require(shape.TwoCellOccupancy.ToArray().Count(value => value != 0) == 2 &&
            shape.EightCellOccupancy.ToArray().Count(value => value != 0) == 2,
            "Sparse shape parent masks must not mark unrelated empty groups.");
        Require(shape.MaterialIds.SequenceEqual(["stone", "gem"]),
            "Custom material identifiers must survive shape conversion.");
    }

    private static void VerifyRandomHierarchySummaries()
    {
        var random = new Random(0x48494552);
        var occupancy = new bool[RayVoxelShape.VoxelCount];
        for (int i = 0; i < occupancy.Length; i++)
            occupancy[i] = random.Next(5) == 0;

        var expectedTwo = new byte[RayVoxelShape.TwoCellCount];
        var expectedEight = new byte[RayVoxelShape.EightCellCount];
        for (int y = 0; y < RayVoxelShape.Size; y++)
        for (int z = 0; z < RayVoxelShape.Size; z++)
        for (int x = 0; x < RayVoxelShape.Size; x++)
        {
            int index = x + RayVoxelShape.Size * (z + RayVoxelShape.Size * y);
            if (!occupancy[index]) continue;
            int twoIndex = (x >> 1) + RayVoxelShape.TwoCellSize *
                ((z >> 1) + RayVoxelShape.TwoCellSize * (y >> 1));
            int eightIndex = (x >> 3) + RayVoxelShape.EightCellSize *
                ((z >> 3) + RayVoxelShape.EightCellSize * (y >> 3));
            expectedTwo[twoIndex] = 255;
            expectedEight[eightIndex] = 255;
        }

        var shape = new RayVoxelShape(occupancy);
        Require(shape.TwoCellOccupancy.Span.SequenceEqual(expectedTwo),
            "Randomized 2³ occupancy summaries disagreed with the fine-voxel oracle.");
        Require(shape.EightCellOccupancy.Span.SequenceEqual(expectedEight),
            "Randomized 8³ occupancy summaries disagreed with the fine-voxel oracle.");
    }

    private static void VerifyChunkShapeSharing()
    {
        var occupancy = new bool[RayVoxelShape.VoxelCount];
        occupancy[17] = true;
        var builder = new RayVoxelChunkDataBuilder();
        builder.Add("stone", 1, 2, 3, occupancy, palette: 4, sunlight: 200, blockLight: 12,
            sunlightTop: 10, sunlightBottom: 20, sunlightPositiveX: 30,
            sunlightNegativeX: 40, sunlightPositiveZ: 50, sunlightNegativeZ: 60);
        builder.Add("stone", 5, 6, 7, occupancy, palette: 4);

        RayVoxelChunkData chunk = builder.Build();
        Require(chunk.Shapes.Length == 1, "Repeated block definitions must share one shape.");
        Require(chunk.UploadBytes == 2L * 15L + RayVoxelShape.HierarchyBytes,
            "Chunk upload accounting must include all three textures for each unique shape.");
        Require(chunk.Instances.Length == 2, "Both block placements must be retained.");
        Require(chunk.Instances[0].ShapeIndex == chunk.Instances[1].ShapeIndex,
            "Repeated block placements must reference the shared shape.");
        Require(chunk.Instances[0].X == 1 && chunk.Instances[0].Y == 2 && chunk.Instances[0].Z == 3,
            "Chunk-local instance coordinates were not preserved.");
        Require(chunk.Instances[0].Palette == 4 && chunk.Instances[0].Sunlight == 200 &&
            chunk.Instances[0].BlockLight == 12, "Instance attributes were not preserved.");
        Require(chunk.Instances[0].SunlightTop == 10 && chunk.Instances[0].SunlightBottom == 20 &&
            chunk.Instances[0].SunlightPositiveX == 30 && chunk.Instances[0].SunlightNegativeX == 40 &&
            chunk.Instances[0].SunlightPositiveZ == 50 && chunk.Instances[0].SunlightNegativeZ == 60,
            "Per-face sunlight attributes were not preserved.");
        Require(chunk.Instances[1].SunlightTop == 255 && chunk.Instances[1].SunlightNegativeZ == 255,
            "Unspecified per-face sunlight must default to full brightness.");
        Require(chunk.Instances[1].X == 5 && chunk.Instances[1].Y == 6 && chunk.Instances[1].Z == 7,
            "Second instance coordinates were not preserved.");

        builder = new RayVoxelChunkDataBuilder();
        builder.Add("stone", 0, 0, 0, occupancy, shapeKey: "shared-cube");
        builder.Add("dirt", 1, 0, 0, occupancy, shapeKey: "shared-cube");
        builder.Add("micro", 255, 255, 255, occupancy,
            flags: RayVoxelInstanceFlags.MicroVoxel, shapeKey: "shared-micro-cube");
        chunk = builder.Build();
        Require(chunk.Shapes.Length == 2, "Shared cube shapes should be stored only once per shape key.");
        Require(chunk.Instances[0].ShapeIndex == chunk.Instances[1].ShapeIndex,
            "Different block materials using the shared cube must reuse one shape.");
        Require(chunk.Instances[2].X == 255 && chunk.Instances[2].Y == 255 && chunk.Instances[2].Z == 255 &&
            chunk.Instances[2].Flags == RayVoxelInstanceFlags.MicroVoxel,
            "Microvoxel grid coordinates and scale flags must be preserved.");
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
