namespace VoxelForge.Native;

internal static class MicroVoxelRayPayloadDiagnostics
{
    public static void RunAll()
    {
        FullPagesShareOneShapeAcrossAChunk();
        PartialDescriptorsMergeIntoOneRayPage();
        RepeatedPagesKeepTheirTranslatedPatternAndMaterials();
        NegativeCoordinatesUseFloorDivision();
        AllSixPageFacesRemainRepresented();
        CancellationStopsPagePreparation();
        SourcesInOneCellMergeAndOpaqueCubesStopRays();
        SparseContentGetsOneProxyBoxPerOctant();
        Console.WriteLine("PASS: compressed microvoxel regions become ray chunk volumes with shared shapes.");
    }

    private static void FullPagesShareOneShapeAcrossAChunk()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 0, 0, 255, 255, 255), 1);
        RayChunkVolume volume = Volume(0, [descriptor], LayerMap((1, 6)))!;

        Equal(1, volume.Shapes.Length, "shared full-page shape");
        Equal(4096, volume.Shapes[0].OccupiedCount, "full-page occupancy");
        Equal(4096, volume.Cells.Count(cell => cell == (1u | 6u << 16 | RayChunkVolume.MicroFlag)), "16³ cells with shape and layer");
    }

    private static void PartialDescriptorsMergeIntoOneRayPage()
    {
        var left = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 0, 0, 7, 15, 15), 1);
        var right = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(8, 0, 0, 15, 15, 15), 2);
        RayChunkVolume volume = Volume(0, [left, right], LayerMap((1, 0), (2, 3)))!;

        Equal(1, volume.Cells.Count(cell => cell != 0), "merged page count");
        RayShapeData shape = volume.Shapes[0];
        Equal(4096, shape.OccupiedCount, "merged occupancy count");
        Equal((ushort)1, Material(shape, 0, 8, 8), "left material");
        Equal((ushort)4, Material(shape, 8, 8, 8), "right material");
        Equal((ushort)4, Material(shape, 15, 0, 0), "right edge material");
    }

    private static void RepeatedPagesKeepTheirTranslatedPatternAndMaterials()
    {
        const int patternX = 5, patternY = -3, patternZ = 7;
        int localX = FloorMod(-patternX, 16);
        int localY = FloorMod(-patternY, 16);
        int localZ = FloorMod(-patternZ, 16);
        int patternIndex = (localY * 16 + localZ) * 16 + localX;
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        occupancy[patternIndex >> 6] |= 1UL << (patternIndex & 63);
        materials[patternIndex] = 4;

        var descriptor = MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(0, 0, 0, 31, 15, 15),
            patternX, patternY, patternZ, occupancy, materials);
        RayChunkVolume volume = Volume(0, [descriptor], LayerMap((4, 6)))!;

        Equal(1, volume.Shapes.Length, "identical repeated-page shape sharing");
        Equal(1u | 6u << 16 | RayChunkVolume.MicroFlag, volume.Cells[0], "first repeated-pattern page");
        Equal(volume.Cells[0], volume.Cells[1], "second page reuses the translated template shape");
        Equal(true, volume.Shapes[0].IsOccupied(0, 0, 0), "translated occupancy at page-local origin");
    }

    private static void NegativeCoordinatesUseFloorDivision()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(-16, 0, 0, -1, 15, 15), 1);
        RayChunkVolume volume = Volume(-1, [descriptor], LayerMap((1, 0)))!;

        Equal(1, volume.Cells.Count(cell => cell != 0), "negative page count");
        Equal(true, volume.Cells[15] != 0, "negative page local X");
        Equal(4096, volume.Shapes[0].OccupiedCount, "negative page occupancy");
    }

    private static void AllSixPageFacesRemainRepresented()
    {
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        var points = new[]
        {
            (0, 8, 8), (15, 8, 8),
            (8, 0, 8), (8, 15, 8),
            (8, 8, 0), (8, 8, 15)
        };
        foreach (var (x, y, z) in points)
        {
            int index = (y * 16 + z) * 16 + x;
            occupancy[index >> 6] |= 1UL << (index & 63);
            materials[index] = 1;
        }

        var descriptor = MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15),
            0, 0, 0, occupancy, materials);
        RayChunkVolume volume = Volume(0, [descriptor], LayerMap((1, 0)))!;
        foreach (var (x, y, z) in points)
            Equal(true, volume.Shapes[0].IsOccupied(x, y, z), $"six-face sample ({x},{y},{z})");
    }

    private static void SourcesInOneCellMergeAndOpaqueCubesStopRays()
    {
        var bottom = new bool[4096];
        Array.Fill(bottom, true, 0, 256);
        var assembler = new RayChunkAssembler();
        assembler.Add(0, 0, 0, RayShapeCache.For(bottom, null, 3, null)!);
        assembler.Loose(0, 0, 0)[15 * 256] = 10; // one voxel on top
        assembler.Loose(2, 0, 0)[0] = 10;        // hidden inside an opaque cube
        RayChunkVolume volume = assembler.Build((x, y, z) => (x, y, z) is (1, 0, 0) or (2, 0, 0))!;

        Equal(1, volume.Shapes.Length, "one merged shape");
        Equal(257, volume.Shapes[0].OccupiedCount, "custom shape and microvoxel merged");
        Equal((ushort)10, Material(volume.Shapes[0], 0, 15, 0), "microvoxel material");
        Equal((ushort)4, Material(volume.Shapes[0], 0, 0, 0), "shape material");
        Equal(RayChunkVolume.StopMarker, volume.Cells[1], "opaque cube stop");
        Equal(RayChunkVolume.StopMarker, volume.Cells[2], "microvoxels inside a cube are dropped");

        // A ray starting inside the cube leaves it; one reaching it from air ends on it.
        RayChunkVolume wide = WideVolume();
        Equal(true, RayVolumeTraversal.Trace(wide, new System.Numerics.Vector3(24, 1, 8),
            new System.Numerics.Vector3(-1, 0, 0), out _), "ray starting in a cube leaves it");
        Equal(false, RayVolumeTraversal.Trace(wide, new System.Numerics.Vector3(40, 1, 8),
            new System.Numerics.Vector3(-1, 0, 0), out _), "cube hides what is behind it");
    }

    private static void SparseContentGetsOneProxyBoxPerOctant()
    {
        var full = new ushort[4096];
        Array.Fill(full, (ushort)1);
        var assembler = new RayChunkAssembler();
        assembler.Add(0, 0, 0, RayShapeEntry.From(full)!);
        assembler.Add(15, 15, 15, RayShapeEntry.From(full)!);
        RayChunkVolume sparse = assembler.Build(static (_, _, _) => false)!;
        Equal(2, sparse.Boxes.Length, "two far corners");
        Equal(new RayChunkVolume.Bounds(240, 240, 240, 256, 256, 256), sparse.Boxes[1], "tight corner box");

        assembler = new RayChunkAssembler();
        assembler.Add(7, 0, 0, RayShapeEntry.From(full)!);
        assembler.Add(8, 0, 0, RayShapeEntry.From(full)!);
        Equal(1, assembler.Build(static (_, _, _) => false)!.Boxes.Length, "touching cells share one box");
    }

    // Shape cells at x = 0 and 3 with an opaque cube at x = 1, so bounds cover the cube.
    private static RayChunkVolume WideVolume()
    {
        var full = new ushort[4096];
        Array.Fill(full, (ushort)1);
        var assembler = new RayChunkAssembler();
        assembler.Add(0, 0, 0, RayShapeEntry.From(full)!);
        assembler.Add(3, 0, 0, RayShapeEntry.From(full)!);
        return assembler.Build((x, y, z) => (x, y, z) is (1, 0, 0))!;
    }

    private static ushort Material(RayShapeData shape, int x, int y, int z) =>
        shape.Materials[x + 16 * (y + 16 * z)];

    private static RayChunkVolume? Volume(int chunkX, MicroVoxelRegionDescriptor[] regions,
        Dictionary<ushort, int> layers)
    {
        var assembler = new RayChunkAssembler();
        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            assembler, chunkX, 0, 0, regions, layers, EmptyParentOccupancy());
        return assembler.Build(static (_, _, _) => false);
    }

    private static void CancellationStopsPagePreparation()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 0, 0, 255, 255, 255), 1);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Throws<OperationCanceledException>(() =>
            MicroVoxelRayPayloadBuilder.AddCompressedRegions(
                new RayChunkAssembler(), 0, 0, 0, [descriptor],
                LayerMap((1, 0)), EmptyParentOccupancy(), cancellation.Token));
    }

    private static Dictionary<ushort, int> LayerMap(params (ushort Id, int LayerBase)[] pairs) =>
        pairs.ToDictionary(pair => pair.Id, pair => pair.LayerBase);

    private static byte[] EmptyParentOccupancy() => new byte[18 * 18 * 18];

    private static int FloorMod(int value, int divisor)
    {
        int remainder = value % divisor;
        return remainder < 0 ? remainder + divisor : remainder;
    }

    private static void Equal<T>(T expected, T actual, string description)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{description}: expected {expected}, got {actual}.");
    }

    private static void Throws<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}
