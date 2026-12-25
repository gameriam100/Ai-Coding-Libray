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
        Console.WriteLine("PASS: compressed microvoxel regions prepare grouped 16³ DDA payloads with shared templates.");
    }

    private static void FullPagesShareOneShapeAcrossAChunk()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 0, 0, 255, 255, 255), 1);
        var builder = new RayVoxelChunkDataBuilder();
        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            builder, 0, 0, 0, [descriptor], LayerMap((1, 0)), EmptyParentOccupancy(), null);

        RayVoxelChunkData data = builder.Build();
        Equal(4096, data.Instances.Length, "16³ parent pages in one render chunk");
        Equal(1, data.Shapes.Length, "shared full-page shape");
        Equal(4096 * 15L + RayVoxelShape.HierarchyBytes, data.UploadBytes, "grouped page upload size");
        Equal((byte)1, data.Shapes[0].GetVoxel(0, 0, 0), "full-page origin");
        Equal((byte)1, data.Shapes[0].GetVoxel(15, 15, 15), "full-page far corner");
        Equal(4096, data.Shapes[0].OccupiedVoxelCount, "full-page occupancy");
    }

    private static void PartialDescriptorsMergeIntoOneRayPage()
    {
        var left = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 0, 0, 7, 15, 15), 1);
        var right = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(8, 0, 0, 15, 15, 15), 2);
        var builder = new RayVoxelChunkDataBuilder();

        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            builder, 0, 0, 0, [left, right], LayerMap((1, 0), (2, 3)),
            EmptyParentOccupancy(), null);

        RayVoxelChunkData data = builder.Build();
        Equal(1, data.Instances.Length, "merged page count");
        Equal(1, data.Shapes.Length, "merged page shape count");
        RayVoxelShape shape = data.Shapes[0];
        Equal(4096, shape.OccupiedVoxelCount, "merged occupancy count");
        Equal((byte)1, shape.GetVoxel(0, 8, 8), "left material code");
        Equal((byte)2, shape.GetVoxel(8, 8, 8), "right material code");
        Equal((byte)2, shape.GetVoxel(15, 0, 0), "right edge material");
        Equal((ushort)0, data.Instances[0].Palette, "minimum palette base");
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
        var builder = new RayVoxelChunkDataBuilder();
        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            builder, 0, 0, 0, [descriptor], LayerMap((4, 6)), EmptyParentOccupancy(), null);

        RayVoxelChunkData data = builder.Build();
        Equal(2, data.Instances.Length, "two repeated-pattern pages");
        Equal(1, data.Shapes.Length, "identical repeated-page shape sharing");
        Equal((ushort)6, data.Instances[0].Palette, "relative material palette");
        Equal((byte)1, data.Shapes[0].GetVoxel(0, 0, 0), "translated occupancy at page-local origin");
        Equal(data.Instances[0].ShapeIndex, data.Instances[1].ShapeIndex,
            "second page reuses the translated template shape");
    }

    private static void NegativeCoordinatesUseFloorDivision()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(-16, 0, 0, -1, 15, 15), 1);
        var builder = new RayVoxelChunkDataBuilder();
        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            builder, -1, 0, 0, [descriptor], LayerMap((1, 0)), EmptyParentOccupancy(), null);

        RayVoxelChunkData data = builder.Build();
        Equal(1, data.Instances.Length, "negative page count");
        Equal((byte)15, data.Instances[0].X, "negative page local X");
        Equal(4096, data.Shapes[0].OccupiedVoxelCount, "negative page occupancy");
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
        var builder = new RayVoxelChunkDataBuilder();
        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            builder, 0, 0, 0, [descriptor], LayerMap((1, 0)), EmptyParentOccupancy(), null);

        RayVoxelChunkData data = builder.Build();
        foreach (var (x, y, z) in points)
            Equal((byte)1, data.Shapes[data.Instances[0].ShapeIndex].GetVoxel(x, y, z),
                $"six-face sample ({x},{y},{z})");
    }

    private static void CancellationStopsPagePreparation()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 0, 0, 255, 255, 255), 1);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Throws<OperationCanceledException>(() =>
            MicroVoxelRayPayloadBuilder.AddCompressedRegions(
                new RayVoxelChunkDataBuilder(), 0, 0, 0, [descriptor],
                LayerMap((1, 0)), EmptyParentOccupancy(), null, cancellation.Token));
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
