namespace VoxelForge.Native;

internal static class RayVoxelChunkDataDiagnostics
{
    public static void RunAll()
    {
        VerifyCubeShape();
        VerifyCustomShapeMaterials();
        VerifyHierarchicalRegionShape();
        VerifyHierarchicalMaterialPacking();
        VerifyUnifiedVoxelClassesShareRayPath();
        VerifyChunkBlockVolumePayload();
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

        var shape = new RayVoxelShape(occupancy, materials, ["stone", "gem"]);
        Require(shape.OccupiedVoxelCount == 2, "Custom shape occupancy count is incorrect.");
        Require(shape.GetVoxel(0, 0, 0) == 1,
            "Material zero must be remapped because zero means empty.");
        Require(shape.GetVoxel(15, 15, 15) == byte.MaxValue,
            "Material 255 must remain available for occupied voxels.");
        Require(shape.GetVoxel(1, 0, 0) == 0, "Empty custom voxels must remain zero.");
        Require(shape.MaterialIds.SequenceEqual(["stone", "gem"]),
            "Custom material identifiers must survive shape conversion.");
    }

    private static void VerifyHierarchicalRegionShape()
    {
        var materials = new byte[RayVoxelShape.HierarchicalVoxelCount];
        materials[0] = 1;
        materials[^1] = byte.MaxValue;

        RayVoxelShape region = RayVoxelShape.CreateHierarchicalRegion(materials);
        Require(region.IsHierarchical && region.Dimension == 64,
            "The hierarchical ray shape must retain its 64³ dimensions.");
        Require(region.OccupiedVoxelCount == 2 && region.UploadBytes == 64L * 64 * 64 + 8 + 512,
            "Hierarchical fine and summary texture byte counts are incorrect.");
        Require(region.GetVoxel(0, 0, 0) == 1 && region.GetVoxel(63, 63, 63) == byte.MaxValue,
            "Hierarchical voxel materials were not copied exactly.");
        Require(region.IsCoarseCellOccupied(0, 0, 0) &&
            region.IsCoarseCellOccupied(63, 63, 63),
            "The 2³ parent occupancy summary omitted a populated group.");
        Require(region.IsFineCellOccupied(0, 0, 0) &&
            region.IsFineCellOccupied(63, 63, 63),
            "The 8³ parent occupancy summary omitted a populated group.");
        Require(region.CoarseOccupancy.Length == 8 && region.FineOccupancy.Length == 512,
            "Hierarchical occupancy summary dimensions are incorrect.");
        Require(region.GetVoxel(-1, 0, 0) == 0 && region.GetVoxel(64, 0, 0) == 0,
            "Out-of-range hierarchical shape reads must be empty.");

        var builder = new RayVoxelChunkDataBuilder();
        builder.AddHierarchicalRegion(4, 8, 12, materials, 9, 33, "diagnostic-region");
        RayVoxelChunkData chunk = builder.Build();
        Require(chunk.Instances.Length == 1 && chunk.Shapes.Length == 1,
            "A hierarchical region must produce one shared shape and placement.");
        Require(chunk.Instances[0].Flags == RayVoxelInstanceFlags.HierarchicalMicroVoxelRegion &&
            chunk.Instances[0].X == 4 && chunk.Instances[0].Y == 8 && chunk.Instances[0].Z == 12,
            "Hierarchical region placement coordinates or scale flags were not preserved.");
        Require(chunk.Instances[0].Palette == 9 && chunk.Instances[0].BlockLight == 33 &&
            chunk.MicroVoxelInstanceCount == 1 && chunk.BlockInstanceCount == 0,
            "Hierarchical region palette, light, or instance counters were not preserved.");
    }

    private static void VerifyHierarchicalMaterialPacking()
    {
        var oneBitMaterials = new byte[RayVoxelShape.HierarchicalVoxelCount];
        oneBitMaterials[0] = 1;
        oneBitMaterials[1] = 1;
        oneBitMaterials[^1] = 1;
        RayVoxelShape oneBit = RayVoxelShape.CreateHierarchicalRegion(oneBitMaterials);
        Require(oneBit.MaterialBits == 1 && oneBit.VoxelsPerByte == 8 && oneBit.StorageWidth == 8,
            "Binary material regions must use one bit per voxel.");
        Require(oneBit.UploadBytes == 64L * 64 * 64 / 8 + 8 + 512,
            "One-bit material packing did not reduce the fine texture to one eighth size.");
        Require(oneBit.GetVoxel(0, 0, 0) == 1 && oneBit.GetVoxel(1, 0, 0) == 1 &&
            oneBit.GetVoxel(63, 63, 63) == 1 && oneBit.GetVoxel(2, 0, 0) == 0,
            "One-bit material extraction changed voxel occupancy.");

        var twoBitMaterials = new byte[RayVoxelShape.HierarchicalVoxelCount];
        twoBitMaterials[0] = 1;
        twoBitMaterials[1] = 2;
        twoBitMaterials[2] = 3;
        RayVoxelShape twoBit = RayVoxelShape.CreateHierarchicalRegion(twoBitMaterials);
        Require(twoBit.MaterialBits == 2 && twoBit.VoxelsPerByte == 4 && twoBit.StorageWidth == 16,
            "Four-material regions must use two bits per voxel.");
        Require(twoBit.GetVoxel(0, 0, 0) == 1 && twoBit.GetVoxel(1, 0, 0) == 2 &&
            twoBit.GetVoxel(2, 0, 0) == 3,
            "Two-bit packed material extraction changed values.");

        var fourBitMaterials = new byte[RayVoxelShape.HierarchicalVoxelCount];
        fourBitMaterials[0] = 1;
        fourBitMaterials[1] = 7;
        fourBitMaterials[2] = 15;
        RayVoxelShape fourBit = RayVoxelShape.CreateHierarchicalRegion(fourBitMaterials);
        Require(fourBit.MaterialBits == 4 && fourBit.VoxelsPerByte == 2 && fourBit.StorageWidth == 32,
            "Sixteen-material regions must use four bits per voxel.");
        Require(fourBit.GetVoxel(0, 0, 0) == 1 && fourBit.GetVoxel(1, 0, 0) == 7 &&
            fourBit.GetVoxel(2, 0, 0) == 15,
            "Four-bit packed material extraction changed values.");
    }

    private static void VerifyUnifiedVoxelClassesShareRayPath()
    {
        var cube = new bool[RayVoxelShape.VoxelCount];
        Array.Fill(cube, true);

        var customOccupancy = new bool[RayVoxelShape.VoxelCount];
        customOccupancy[0] = true;
        customOccupancy[15 + 16 * (15 + 16 * 15)] = true;

        var tinyOccupancy = new bool[RayVoxelShape.VoxelCount];
        tinyOccupancy[1 + 16 * (2 + 16 * 3)] = true;

        var builder = new RayVoxelChunkDataBuilder();
        builder.Add("stone", 0, 0, 0, cube,
            palette: 3, shapeKey: "block:full-cube");
        builder.Add("custom-3d-block", 1, 0, 0, customOccupancy,
            palette: 6, shapeKey: "block:shape:custom-3d-block");
        builder.Add("microvoxel-page", 2, 0, 0, tinyOccupancy,
            palette: 9, flags: RayVoxelInstanceFlags.MicroVoxel,
            shapeKey: "micro:single-voxel");

        var hierarchyMaterials = new byte[RayVoxelShape.HierarchicalVoxelCount];
        hierarchyMaterials[0] = 1;
        hierarchyMaterials[^1] = 2;
        builder.AddHierarchicalRegion(4, 0, 0, hierarchyMaterials,
            palette: 12, blockLight: 21, shapeKey: "micro64:two-voxels");

        RayVoxelChunkData rayData = builder.Build();
        Require(rayData.Instances.Length == 4,
            "Regular blocks, custom 3D blocks, legacy micro pages, and 64³ regions must all produce ray instances.");
        Require(rayData.BlockInstanceCount == 2 && rayData.MicroVoxelInstanceCount == 2,
            "The unified ray payload must classify full/custom blocks separately from both tiny-voxel scales.");
        Require(rayData.Shapes.Any(shape => shape.Dimension == RayVoxelShape.Size) &&
            rayData.Shapes.Any(shape => shape.Dimension == RayVoxelShape.HierarchicalSize),
            "The unified renderer must accept both 16³ block shapes and hierarchical 64³ micro regions.");

        IndexedChunkMesh rayOnlyChunk = IndexedChunkMesh.Empty with { RayVoxelData = rayData };
        Require(rayOnlyChunk.VertexCount == 0 && rayOnlyChunk.QuadCount == 0 &&
            rayOnlyChunk.HasRayVoxelData && !rayOnlyChunk.IsEmpty,
            "The upload pipeline must retain ray-only chunks without legacy indexed mesh vertices.");
        Require(rayOnlyChunk.Details.Length == 0,
            "Ray-only world chunks must not require legacy per-chunk detail geometry.");
        Require(rayOnlyChunk.RayVoxelData.Instances.Any(instance =>
            instance.Flags == 0) &&
            rayOnlyChunk.RayVoxelData.Instances.Any(instance =>
                instance.Flags == RayVoxelInstanceFlags.MicroVoxel) &&
            rayOnlyChunk.RayVoxelData.Instances.Any(instance =>
                instance.Flags == RayVoxelInstanceFlags.HierarchicalMicroVoxelRegion),
            "All world voxel scales must be represented by the same ray-only chunk payload.");
    }

    private static void VerifyChunkBlockVolumePayload()
    {
        var occupancy = new bool[RayVoxelShape.VoxelCount];
        var materials = new byte[RayVoxelShape.VoxelCount];
        var lighting = new byte[RayVoxelShape.VoxelCount * 4];
        int stone = 0 + 16 * (0 + 16 * 0);
        int dirt = 7 + 16 * (9 + 16 * 12);
        occupancy[stone] = true;
        occupancy[dirt] = true;
        materials[stone] = 1;
        materials[dirt] = 2;
        lighting[stone * 4] = 0xF2;
        lighting[stone * 4 + 1] = 0x34;
        lighting[stone * 4 + 2] = 0x56;
        lighting[stone * 4 + 3] = 180;

        var builder = new RayVoxelChunkDataBuilder();
        builder.Add("chunk-block-volume", 0, 0, 0, occupancy, materials,
            palette: 6,
            flags: RayVoxelInstanceFlags.ChunkBlockVolume,
            shapeKey: "block:chunk-volume",
            materialIds: ["stone", "dirt"],
            blockLighting: lighting);

        RayVoxelChunkData chunk = builder.Build();
        Require(chunk.Instances.Length == 1 && chunk.Shapes.Length == 1,
            "A normal block chunk volume must use one proxy instance and one packed texture.");
        Require(chunk.BlockInstanceCount == 1 && chunk.MicroVoxelInstanceCount == 0 &&
            chunk.Instances[0].Flags == RayVoxelInstanceFlags.ChunkBlockVolume,
            "Chunk block volume must remain in the normal-block instance category.");
        Require(chunk.Instances[0].X == 0 && chunk.Instances[0].Y == 0 && chunk.Instances[0].Z == 0 &&
            chunk.Instances[0].Palette == 6,
            "Chunk block volume placement or palette is incorrect.");
        Require(chunk.Shapes[0].Dimension == 16 &&
            chunk.Shapes[0].GetVoxel(0, 0, 0) == 1 &&
            chunk.Shapes[0].GetVoxel(7, 12, 9) == 2 &&
            chunk.Shapes[0].GetVoxel(1, 0, 0) == 0,
            "Chunk material volume lost cell occupancy or relative palette IDs.");
        Require(chunk.Shapes[0].HasBlockLighting &&
            chunk.Shapes[0].BlockLighting.Length == RayVoxelShape.VoxelCount * 4 &&
            chunk.Shapes[0].UploadBytes == RayVoxelShape.VoxelCount * 5L,
            "Chunk block volume must carry one RGBA lighting texel per block cell.");
        Require(chunk.Shapes[0].MaterialIds.SequenceEqual(["stone", "dirt"]),
            "Chunk block material identifiers were not retained.");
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
        Require(chunk.Instances.Length == 2, "Both block placements must be retained.");
        Require(chunk.BlockInstanceCount == 2 && chunk.MicroVoxelInstanceCount == 0,
            "Normal block payloads must be counted separately from microvoxels.");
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
        Require(chunk.BlockInstanceCount == 2 && chunk.MicroVoxelInstanceCount == 1,
            "Normal/custom and microvoxel instance counts must remain distinct.");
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
