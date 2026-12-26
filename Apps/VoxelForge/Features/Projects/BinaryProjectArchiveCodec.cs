using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace VoxelForge.Native;

internal readonly record struct BinaryProjectRun(int X, int Z, int StartY, int Length, ushort PaletteIndex);
internal sealed record BinaryProjectArchive(
    byte[] Metadata,
    IReadOnlyList<string> Palette,
    IReadOnlyList<BinaryProjectRun> Runs,
    IReadOnlyList<MicroVoxelRegionArchiveRecord>? MicroVoxelRegions = null);

/// <summary>Platform-independent binary archive codec, shared by the app and regression tests.</summary>
internal static class BinaryProjectArchiveCodec
{
    private static readonly byte[] Magic = "VXFP"u8.ToArray();
    internal const ushort CurrentVersion = 2;
    internal const int MaximumMetadataBytes = 64 * 1024 * 1024;
    internal const int MaximumRuns = WorldLimits.MaxLoadBlocks;
    internal const int MaximumBlocks = WorldLimits.MaxLoadBlocks;
    internal const int MaximumPaletteEntries = ushort.MaxValue;

    internal static void Write(Stream destination, BinaryProjectArchive archive)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(archive);
        if (!destination.CanWrite) throw new ArgumentException("Destination stream is not writable.", nameof(destination));
        if (archive.Metadata.Length > MaximumMetadataBytes) throw new InvalidDataException("Project metadata is too large.");
        if (archive.Palette.Count > MaximumPaletteEntries) throw new InvalidDataException("The project uses too many block types.");
        if (archive.Runs.Count > MaximumRuns) throw new InvalidDataException("The project contains too many RLE runs.");

        destination.Write(Magic);
        using var header = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true);
        header.Write(CurrentVersion);
        header.Flush();
        using var compressed = new BrotliStream(destination, CompressionLevel.Optimal, leaveOpen: true);
        using var writer = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true);
        writer.Write(archive.Metadata.Length);
        writer.Write(archive.Metadata);
        writer.Write(archive.Palette.Count);
        foreach (string id in archive.Palette) WriteString(writer, id);
        writer.Write(archive.Runs.Count);
        foreach (BinaryProjectRun run in archive.Runs)
        {
            writer.Write(run.X);
            writer.Write(run.Z);
            writer.Write(run.StartY);
            writer.Write(run.Length);
            writer.Write(run.PaletteIndex);
        }
        MicroVoxelRegionPersistenceBinaryCodec.Write(writer, archive.MicroVoxelRegions);
        writer.Flush();
    }

    internal static BinaryProjectArchive Read(Stream source, int maxHorizontalCoordinate, int worldHeight,
        ISet<string> knownBlockIds)
    {
        ArgumentNullException.ThrowIfNull(knownBlockIds);
        return Read(source, maxHorizontalCoordinate, worldHeight, knownBlockIds.Contains);
    }

    internal static BinaryProjectArchive Read(Stream source, int maxHorizontalCoordinate, int worldHeight,
        Func<string, bool> isKnownBlockId)
    {
        ArgumentNullException.ThrowIfNull(isKnownBlockId);
        return Read(source, maxHorizontalCoordinate, worldHeight, _ => isKnownBlockId);
    }

    /// <summary>The custom blocks a project defines in its own metadata.</summary>
    internal static HashSet<string> DefinedBlockIds(byte[] metadata)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using JsonDocument document = JsonDocument.Parse(metadata);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return ids;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (!(property.Name.Equals("CustomTextureBlocks", StringComparison.OrdinalIgnoreCase) ||
                  property.Name.Equals("CustomColorBlocks", StringComparison.OrdinalIgnoreCase)) ||
                property.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement block in property.Value.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                foreach (JsonProperty field in block.EnumerateObject())
                    if (field.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) &&
                        field.Value.ValueKind == JsonValueKind.String)
                        ids.Add(field.Value.GetString()!);
            }
        }
        return ids;
    }

    /// <summary>The palette check is built from the metadata, which may define blocks.</summary>
    internal static BinaryProjectArchive Read(Stream source, int maxHorizontalCoordinate, int worldHeight,
        Func<byte[], Func<string, bool>> knownFor)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(knownFor);
        using var header = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        byte[] magic = header.ReadBytes(4);
        if (!magic.SequenceEqual(Magic)) throw new InvalidDataException("Invalid VoxelForge project signature.");
        ushort version = header.ReadUInt16();
        if (version is not (1 or CurrentVersion))
            throw new InvalidDataException($"Unsupported VoxelForge project version: {version}.");

        using var compressed = new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new BinaryReader(compressed, Encoding.UTF8, leaveOpen: true);
        int metadataLength = ReadCount(reader, MaximumMetadataBytes, "metadata length");
        byte[] metadata = reader.ReadBytes(metadataLength);
        if (metadata.Length != metadataLength) throw new EndOfStreamException("The project metadata is incomplete.");
        using (JsonDocument.Parse(metadata)) { }
        Func<string, bool> isKnownBlockId = knownFor(metadata);

        int paletteCount = ReadCount(reader, MaximumPaletteEntries, "palette size");
        var palette = new string[paletteCount];
        for (int i = 0; i < palette.Length; i++)
        {
            string id = ReadString(reader);
            if (!isKnownBlockId(id)) throw new InvalidDataException($"This project uses an unknown block type: {id}.");
            palette[i] = id;
        }

        int runCount = ReadCount(reader, MaximumRuns, "RLE run count");
        var runs = new BinaryProjectRun[runCount];
        long totalBlocks = 0;
        for (int i = 0; i < runs.Length; i++)
        {
            int x = reader.ReadInt32(), z = reader.ReadInt32(), startY = reader.ReadInt32(), length = reader.ReadInt32();
            ushort paletteIndex = reader.ReadUInt16();
            if (Math.Abs((long)x) > maxHorizontalCoordinate || Math.Abs((long)z) > maxHorizontalCoordinate ||
                startY < 0 || length < 1 || (long)startY + length > worldHeight || paletteIndex >= palette.Length)
                throw new InvalidDataException("The project contains an invalid voxel run.");
            totalBlocks += length;
            if (totalBlocks > MaximumBlocks) throw new InvalidDataException("The project contains too many blocks.");
            runs[i] = new BinaryProjectRun(x, z, startY, length, paletteIndex);
        }
        IReadOnlyList<MicroVoxelRegionArchiveRecord> microVoxelRegions =
            version >= 2
                ? MicroVoxelRegionPersistenceBinaryCodec.Read(reader)
                : Array.Empty<MicroVoxelRegionArchiveRecord>();
        if (compressed.ReadByte() != -1) throw new InvalidDataException("The project contains unexpected trailing data.");
        return new BinaryProjectArchive(metadata, palette, runs, microVoxelRegions);
    }

    private static int ReadCount(BinaryReader reader, int maximum, string name)
    {
        int value = reader.ReadInt32();
        if (value < 0 || value > maximum) throw new InvalidDataException($"Invalid project {name}.");
        return value;
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length is 0 or > 256) throw new InvalidDataException("A project palette entry has an invalid block ID.");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadString(BinaryReader reader)
    {
        int length = ReadCount(reader, 256, "palette string length");
        if (length == 0) throw new InvalidDataException("A project palette entry has an empty block ID.");
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException("The project palette is incomplete.");
        return new UTF8Encoding(false, true).GetString(bytes);
    }
}
