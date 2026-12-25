using System.Text;
using System.Text.Json;

namespace VoxelForge.Native;

internal static class BinaryProjectArchiveDiagnostics
{
    public static void RunAll()
    {
        RoundTripPreservesMetadataPaletteAndRuns();
        RoundTripPreservesCompressedMicroVoxelRegions();
        ReadsVersionOneArchivesWithoutRegionSections();
        RejectsMalformedArchives();
        LegacyJsonRemainsReadable();
        Console.WriteLine("PASS: binary project round-trip, descriptor payloads, version-one compatibility, malformed archive rejection, and legacy JSON DTO compatibility.");
    }

    private static void RoundTripPreservesMetadataPaletteAndRuns()
    {
        byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new LegacyProjectFixture
        {
            SelectedBlockId = "stone",
            Blocks = [new LegacyBlockFixture { X = -12, Y = 3, Z = 44, Id = "stone" }]
        });
        var expected = new BinaryProjectArchive(metadata,
            new[] { "stone", "grass_block" },
            new[]
            {
                new BinaryProjectRun(-12, 44, 3, 4, 0),
                new BinaryProjectRun(8, -9, 0, 2, 1)
            });
        using var stream = new MemoryStream();
        BinaryProjectArchiveCodec.Write(stream, expected);
        stream.Position = 0;
        var actual = BinaryProjectArchiveCodec.Read(stream, 30_000, 256,
            new HashSet<string>(["stone", "grass_block"], StringComparer.OrdinalIgnoreCase));

        using JsonDocument expectedJson = JsonDocument.Parse(expected.Metadata);
        using JsonDocument actualJson = JsonDocument.Parse(actual.Metadata);
        if (expectedJson.RootElement.GetProperty("SelectedBlockId").GetString() !=
            actualJson.RootElement.GetProperty("SelectedBlockId").GetString())
            throw new InvalidOperationException("Binary archive metadata did not round-trip.");
        if (!expected.Palette.SequenceEqual(actual.Palette) || !expected.Runs.SequenceEqual(actual.Runs))
            throw new InvalidOperationException("Binary archive palette or voxel runs did not round-trip.");
    }

    private static void RoundTripPreservesCompressedMicroVoxelRegions()
    {
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        int first = 0;
        occupancy[first >> 6] |= 1UL << (first & 63);
        materials[first] = 1;
        int second = (15 * 16 + 15) * 16 + 15;
        occupancy[second >> 6] |= 1UL << (second & 63);
        materials[second] = 2;
        var descriptor = MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(-16, 16, 0, 47, 79, 31),
            -16, 16, 0, occupancy, materials);
        MicroVoxelRegionArchiveRecord[] records =
            MicroVoxelRegionPersistenceCodec.Capture([descriptor], id => id switch
            {
                1 => "stone",
                2 => "lapis_block",
                _ => ""
            });
        byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new LegacyProjectFixture
        {
            SelectedBlockId = "stone",
            Blocks = []
        });
        var expected = new BinaryProjectArchive(
            metadata, ["stone"],
            [new BinaryProjectRun(0, 0, 0, 1, 0)],
            records);

        using var stream = new MemoryStream();
        BinaryProjectArchiveCodec.Write(stream, expected);
        stream.Position = 0;
        BinaryProjectArchive actual = BinaryProjectArchiveCodec.Read(
            stream, 30_000, 256,
            new HashSet<string>(["stone", "lapis_block"], StringComparer.OrdinalIgnoreCase));

        if (actual.MicroVoxelRegions is null || actual.MicroVoxelRegions.Count != 1)
            throw new InvalidOperationException("Compressed microvoxel records did not round-trip in the binary section.");
        MicroVoxelRegionDescriptor[] restored = MicroVoxelRegionPersistenceCodec.Restore(
            actual.MicroVoxelRegions,
            id => id switch
            {
                "stone" => (ushort)7,
                "lapis_block" => (ushort)9,
                _ => (ushort)0
            });
        if (!restored[0].TryGetMaterial(-16, 16, 0, out ushort firstMaterial) || firstMaterial != 7 ||
            !restored[0].TryGetMaterial(-1, 31, 15, out ushort secondMaterial) || secondMaterial != 9)
            throw new InvalidOperationException("Compressed microvoxel material IDs did not round-trip through the binary section.");
    }

    private static void ReadsVersionOneArchivesWithoutRegionSections()
    {
        byte[] metadata = Encoding.UTF8.GetBytes("{}");
        using var stream = new MemoryStream();
        stream.Write("VXFP"u8);
        using (var header = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            header.Write((ushort)1);
            header.Flush();
        }
        using (var compressed = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true))
        using (var writer = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(metadata.Length);
            writer.Write(metadata);
            writer.Write(0); // Palette count.
            writer.Write(0); // Run count.
            writer.Flush();
        }

        stream.Position = 0;
        BinaryProjectArchive archive = BinaryProjectArchiveCodec.Read(
            stream, 30_000, 256, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (archive.MicroVoxelRegions is null || archive.MicroVoxelRegions.Count != 0)
            throw new InvalidOperationException("Version-one binary archives must load with an empty compressed-region set.");
    }

    private static void RoundTripPreservesCompressedMicroVoxelRegions()
    {
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        int first = 0;
        occupancy[first >> 6] |= 1UL << (first & 63);
        materials[first] = 1;
        int second = (15 * 16 + 15) * 16 + 15;
        occupancy[second >> 6] |= 1UL << (second & 63);
        materials[second] = 2;
        var descriptor = MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(-16, 16, 0, 47, 79, 31),
            -16, 16, 0, occupancy, materials);
        MicroVoxelRegionArchiveRecord[] records =
            MicroVoxelRegionPersistenceCodec.Capture([descriptor], id => id switch
            {
                1 => "stone",
                2 => "lapis_block",
                _ => ""
            });
        byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new LegacyProjectFixture
        {
            SelectedBlockId = "stone",
            Blocks = []
        });
        var expected = new BinaryProjectArchive(
            metadata, ["stone"],
            [new BinaryProjectRun(0, 0, 0, 1, 0)],
            records);

        using var stream = new MemoryStream();
        BinaryProjectArchiveCodec.Write(stream, expected);
        stream.Position = 0;
        BinaryProjectArchive actual = BinaryProjectArchiveCodec.Read(
            stream, 30_000, 256,
            new HashSet<string>(["stone", "lapis_block"], StringComparer.OrdinalIgnoreCase));

        if (actual.MicroVoxelRegions is null || actual.MicroVoxelRegions.Count != 1)
            throw new InvalidOperationException("Compressed microvoxel records did not round-trip in the binary section.");
        MicroVoxelRegionDescriptor[] restored = MicroVoxelRegionPersistenceCodec.Restore(
            actual.MicroVoxelRegions,
            id => id switch
            {
                "stone" => (ushort)7,
                "lapis_block" => (ushort)9,
                _ => (ushort)0
            });
        if (!restored[0].TryGetMaterial(-16, 16, 0, out ushort firstMaterial) || firstMaterial != 7 ||
            !restored[0].TryGetMaterial(-1, 31, 15, out ushort secondMaterial) || secondMaterial != 9)
            throw new InvalidOperationException("Compressed microvoxel material IDs did not round-trip through the binary section.");
    }

    private static void ReadsVersionOneArchivesWithoutRegionSections()
    {
        byte[] metadata = Encoding.UTF8.GetBytes("{}");
        using var stream = new MemoryStream();
        stream.Write("VXFP"u8);
        using (var header = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            header.Write((ushort)1);
            header.Flush();
        }
        using (var compressed = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true))
        using (var writer = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(metadata.Length);
            writer.Write(metadata);
            writer.Write(0); // Palette count.
            writer.Write(0); // Run count.
            writer.Flush();
        }

        stream.Position = 0;
        BinaryProjectArchive archive = BinaryProjectArchiveCodec.Read(
            stream, 30_000, 256, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (archive.MicroVoxelRegions is null || archive.MicroVoxelRegions.Count != 0)
            throw new InvalidOperationException("Version-one binary archives must load with an empty compressed-region set.");
    }

    private static void RejectsMalformedArchives()
    {
        ExpectInvalid(() => Read([0, 1, 2], ["stone"]), "truncated header");
        ExpectInvalid(() => Read([0x56, 0x58, 0x46, 0x50, 99, 0], ["stone"]), "unsupported version");

        using var valid = new MemoryStream();
        BinaryProjectArchiveCodec.Write(valid, new BinaryProjectArchive(
            Encoding.UTF8.GetBytes("{}"), ["stone"], [new BinaryProjectRun(0, 0, 0, 1, 0)]));
        byte[] bytes = valid.ToArray();
        Array.Resize(ref bytes, 7); // Keep the archive header and only one compressed byte.
        ExpectInvalid(() => Read(bytes, ["stone"]), "truncated compressed payload");

        using var invalidRun = new MemoryStream();
        BinaryProjectArchiveCodec.Write(invalidRun, new BinaryProjectArchive(
            Encoding.UTF8.GetBytes("{}"), ["stone"], [new BinaryProjectRun(0, 0, 255, 2, 0)]));
        ExpectInvalid(() => Read(invalidRun.ToArray(), ["stone"], 256), "out-of-bounds voxel run");

        using var unknownMaterial = new MemoryStream();
        BinaryProjectArchiveCodec.Write(unknownMaterial, new BinaryProjectArchive(
            Encoding.UTF8.GetBytes("{}"), ["missing_block"], [new BinaryProjectRun(0, 0, 0, 1, 0)]));
        ExpectInvalid(() => Read(unknownMaterial.ToArray(), ["stone"]), "unknown palette material");
    }

    private static void LegacyJsonRemainsReadable()
    {
        const string legacy = """{"SelectedBlockId":"stone","Blocks":[{"X":-2,"Y":7,"Z":9,"Id":"stone"}]}""";
        LegacyProjectFixture? dto = JsonSerializer.Deserialize<LegacyProjectFixture>(legacy);
        if (dto?.SelectedBlockId != "stone" || dto.Blocks?.Count != 1 ||
            dto.Blocks[0].X != -2 || dto.Blocks[0].Y != 7 || dto.Blocks[0].Z != 9)
            throw new InvalidOperationException("Legacy JSON project shape no longer deserializes.");
    }

    private static BinaryProjectArchive Read(byte[] bytes, string[] known, int height = 256)
    {
        using var stream = new MemoryStream(bytes);
        return BinaryProjectArchiveCodec.Read(stream, 30_000, height,
            new HashSet<string>(known, StringComparer.OrdinalIgnoreCase));
    }

    private static void ExpectInvalid(Action action, string scenario)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or JsonException)
        { return; }
        throw new InvalidOperationException($"Malformed project test did not reject {scenario}.");
    }

    private sealed class LegacyProjectFixture
    {
        public string? SelectedBlockId { get; set; }
        public List<LegacyBlockFixture>? Blocks { get; set; }
    }

    private sealed class LegacyBlockFixture
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public string? Id { get; set; }
    }
}
