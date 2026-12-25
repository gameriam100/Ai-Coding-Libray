using System.Text.Json;

namespace VoxelForge.Native;

internal static class MicroVoxelRegionPersistenceDiagnostics
{
    public static void RunAll()
    {
        UniformRegionRoundTripsWithoutExpansion();
        RepeatedPatternPreservesPaletteAndGlobalPhase();
        JsonRoundTripKeepsLegacyStableMaterialIds();
        VersionedBinarySidecarRoundTripsWithoutJsonExpansion();
        InvalidRecordsAreRejectedBeforeRestore();
        OverlappingRegionsAreRejectedAsOneSet();
        MaterialPaletteValidationIsStrict();
        Console.WriteLine("PASS: compressed microvoxel regions persist as bounded stable-ID descriptors, binary sidecars, and atomic replacement sets.");
    }

    private static void UniformRegionRoundTripsWithoutExpansion()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(-32, 16, -48, 3_999_967, 115, -48), 7);
        MicroVoxelRegionArchiveRecord[] records =
            MicroVoxelRegionPersistenceCodec.Capture([descriptor], id => id == 7 ? "stone" : "");
        MicroVoxelRegionDescriptor[] restored =
            MicroVoxelRegionPersistenceCodec.Restore(records, id => id == "stone" ? (ushort)19 : (ushort)0);

        Equal(1, records.Length, "one uniform save descriptor");
        Equal("stone", records[0].UniformMaterialId, "stable uniform material ID");
        Equal(descriptor.Bounds, restored[0].Bounds, "uniform bounds");
        Equal(MicroVoxelRegionKind.UniformMaterial, restored[0].Kind, "uniform descriptor kind");
        Equal(400_000_000L, restored[0].CountOccupied(restored[0].Bounds), "400-million logical positions retained");
        True(restored[0].TryGetMaterial(123_456, 16, -48, out ushort material), "uniform lookup");
        Equal((ushort)19, material, "runtime material remapped through stable block ID");
    }

    private static void RepeatedPatternPreservesPaletteAndGlobalPhase()
    {
        int originX = -5, originY = 11, originZ = -33;
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        Set(occupancy, materials, 0, 0, 0, 10);
        Set(occupancy, materials, 15, 15, 15, 20);
        Set(occupancy, materials, 3, 8, 12, 10);

        var descriptor = MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(-37, -21, -65, 91, 74, 103),
            originX, originY, originZ, occupancy, materials);
        MicroVoxelRegionArchiveRecord[] records =
            MicroVoxelRegionPersistenceCodec.Capture([descriptor], id => id switch
            {
                10 => "oak_planks",
                20 => "lapis_block",
                _ => ""
            });
        MicroVoxelRegionDescriptor[] restored =
            MicroVoxelRegionPersistenceCodec.Restore(records, id => id switch
            {
                "oak_planks" => (ushort)2,
                "lapis_block" => (ushort)8,
                _ => (ushort)0
            });

        Equal(1, records.Length, "one repeated save descriptor");
        Equal(2, records[0].MaterialPalette.Length, "compact unique material palette");
        True(records[0].MaterialPalette.Contains("oak_planks"), "wood palette ID");
        True(records[0].MaterialPalette.Contains("lapis_block"), "lapis palette ID");
        Equal(originX, restored[0].PatternOriginX, "global pattern origin X");
        Equal(originY, restored[0].PatternOriginY, "global pattern origin Y");
        Equal(originZ, restored[0].PatternOriginZ, "global pattern origin Z");

        for (int y = -21; y <= 74; y += 7)
        for (int z = -65; z <= 103; z += 9)
        for (int x = -37; x <= 91; x += 11)
        {
            bool expected = descriptor.TryGetMaterial(x, y, z, out ushort original);
            bool actual = restored[0].TryGetMaterial(x, y, z, out ushort restoredId);
            Equal(expected, actual, $"repeated occupancy at {x},{y},{z}");
            if (expected)
            {
                string expectedId = original == 10 ? "oak_planks" : "lapis_block";
                ushort expectedRuntimeId = expectedId == "oak_planks" ? (ushort)2 : (ushort)8;
                Equal(expectedRuntimeId, restoredId, $"repeated material at {x},{y},{z}");
            }
        }
    }

    private static void JsonRoundTripKeepsLegacyStableMaterialIds()
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 16, 0, 15, 31, 15), 3);
        MicroVoxelRegionArchiveRecord[] records =
            MicroVoxelRegionPersistenceCodec.Capture([descriptor], _ => "stone");
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(records);
        MicroVoxelRegionArchiveRecord[]? parsed =
            JsonSerializer.Deserialize<MicroVoxelRegionArchiveRecord[]>(json);
        True(parsed is not null, "JSON archive record deserializes");
        MicroVoxelRegionDescriptor[] restored =
            MicroVoxelRegionPersistenceCodec.Restore(parsed, id => id == "stone" ? (ushort)3 : (ushort)0);
        Equal("stone", parsed![0].UniformMaterialId, "serialized block ID");
        Equal(4096L, restored[0].CountOccupied(restored[0].Bounds), "JSON round-trip occupancy");
    }

    private static void VersionedBinarySidecarRoundTripsWithoutJsonExpansion()
    {
        var uniform = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(-32, 0, -16, 3_999_967, 99, -16), 5);
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        Set(occupancy, materials, 0, 0, 0, 5);
        Set(occupancy, materials, 15, 15, 15, 6);
        var repeated = MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(0, 100, 0, 31, 131, 31),
            0, 100, 0, occupancy, materials);
        MicroVoxelRegionArchiveRecord[] source =
            MicroVoxelRegionPersistenceCodec.Capture([uniform, repeated], id => id switch
            {
                5 => "stone",
                6 => "lapis_block",
                _ => ""
            });

        using var sidecar = new MemoryStream();
        MicroVoxelRegionPersistenceBinaryCodec.WriteSidecar(sidecar, source);
        sidecar.Position = 0;
        MicroVoxelRegionArchiveRecord[] decoded =
            MicroVoxelRegionPersistenceBinaryCodec.ReadSidecar(sidecar);
        MicroVoxelRegionDescriptor[] restored =
            MicroVoxelRegionPersistenceCodec.Restore(decoded, id => id switch
            {
                "stone" => (ushort)2,
                "lapis_block" => (ushort)9,
                _ => (ushort)0
            });

        Equal(2, decoded.Length, "binary sidecar record count");
        Equal("stone", decoded[0].UniformMaterialId, "binary uniform stable ID");
        Equal("lapis_block", decoded[1].MaterialPalette.Single(id => id == "lapis_block"),
            "binary repeated material palette");
        Equal(400_000_000L, restored[0].CountOccupied(restored[0].Bounds),
            "binary sidecar keeps 400-million logical positions compressed");
        True(restored[1].TryGetMaterial(0, 100, 0, out ushort first), "binary repeated first cell");
        Equal((ushort)2, first, "binary repeated first stable material mapping");
        True(restored[1].TryGetMaterial(15, 115, 15, out ushort last), "binary repeated far cell");
        Equal((ushort)9, last, "binary repeated far stable material mapping");

        byte[] truncated = sidecar.ToArray()[..6];
        using var truncatedStream = new MemoryStream(truncated);
        Throws<Exception>(
            () => MicroVoxelRegionPersistenceBinaryCodec.ReadSidecar(truncatedStream),
            "truncated sidecar header");
    }

    private static void InvalidRecordsAreRejectedBeforeRestore()
    {
        var invalid = new MicroVoxelRegionArchiveRecord
        {
            Bounds = new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15),
            Kind = MicroVoxelRegionKind.RepeatedPattern,
            Occupancy = new byte[10],
            MaterialIndices = new byte[MicroVoxelRegionDescriptor.PatternCellCount * 2],
            MaterialPalette = ["stone"]
        };
        Throws<InvalidDataException>(
            () => MicroVoxelRegionPersistenceCodec.Restore([invalid], _ => 1),
            "short occupancy payload");

        var unknown = new MicroVoxelRegionArchiveRecord
        {
            Bounds = new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15),
            Kind = MicroVoxelRegionKind.UniformMaterial,
            UniformMaterialId = "missing_block"
        };
        Throws<InvalidDataException>(
            () => MicroVoxelRegionPersistenceCodec.Restore([unknown], _ => (ushort)0),
            "unknown runtime material ID");

        Throws<InvalidDataException>(
            () => MicroVoxelRegionPersistenceCodec.Restore(
                [new MicroVoxelRegionArchiveRecord
                {
                    Bounds = new MicroVoxelRegionBounds(1, 0, 0, 0, 15, 15),
                    Kind = MicroVoxelRegionKind.UniformMaterial,
                    UniformMaterialId = "stone"
                }],
                _ => 1),
            "reversed region bounds");
    }

    private static void OverlappingRegionsAreRejectedAsOneSet()
    {
        MicroVoxelRegionArchiveRecord[] records =
        [
            new()
            {
                Bounds = new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15),
                Kind = MicroVoxelRegionKind.UniformMaterial,
                UniformMaterialId = "stone"
            },
            new()
            {
                Bounds = new MicroVoxelRegionBounds(8, 0, 0, 23, 15, 15),
                Kind = MicroVoxelRegionKind.UniformMaterial,
                UniformMaterialId = "dirt"
            }
        ];
        Throws<InvalidDataException>(
            () => MicroVoxelRegionPersistenceCodec.Restore(records, id => id == "stone" ? (ushort)1 : (ushort)2),
            "overlapping descriptor bounds");
    }

    private static void MaterialPaletteValidationIsStrict()
    {
        var occupancy = new byte[MicroVoxelRegionDescriptor.PatternWordCount * sizeof(ulong)];
        occupancy[0] = 1;
        var indices = new byte[MicroVoxelRegionDescriptor.PatternCellCount * sizeof(ushort)];
        indices[0] = 1; // Palette entry 1 is missing.
        var invalid = new MicroVoxelRegionArchiveRecord
        {
            Bounds = new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15),
            Kind = MicroVoxelRegionKind.RepeatedPattern,
            Occupancy = occupancy,
            MaterialIndices = indices,
            MaterialPalette = ["stone"]
        };
        Throws<InvalidDataException>(
            () => MicroVoxelRegionPersistenceCodec.Restore([invalid], _ => 1),
            "out-of-range material palette index");
    }

    private static void Set(ulong[] occupancy, ushort[] materials, int x, int y, int z, ushort material)
    {
        int index = (y * 16 + z) * 16 + x;
        occupancy[index >> 6] |= 1UL << (index & 63);
        materials[index] = material;
    }

    private static void True(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException($"Persistence diagnostic failed: {scenario}.");
    }

    private static void Equal<T>(T expected, T actual, string scenario)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{scenario}: expected {expected}, got {actual}.");
    }

    private static void Throws<TException>(Action action, string scenario) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"{scenario}: expected {typeof(TException).Name}.");
    }
}
