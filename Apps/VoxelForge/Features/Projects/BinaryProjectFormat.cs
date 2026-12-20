using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private static readonly byte[] BinaryProjectMagic = "VXFP"u8.ToArray();
    private const ushort BinaryProjectVersion = 1;
    private const int MaximumProjectMetadataBytes = 16 * 1024 * 1024;
    private const int MaximumProjectRuns = 2_000_000;
    private const int MaximumProjectBlocks = 2_000_000;
    private const int MaximumPaletteEntries = ushort.MaxValue;

    private void WriteBinaryProject(
        Stream destination,
        ProjectDto metadata,
        RleVoxelWorld.Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(snapshot);

        byte[] metadataBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);
        if (metadataBytes.Length > MaximumProjectMetadataBytes)
            throw new InvalidDataException("Project metadata is too large.");

        var palette = new List<string>();
        var paletteByRuntimeType = new Dictionary<ushort, ushort>();
        foreach (RleVoxelSpan span in snapshot.Storage.EnumerateSpans())
        {
            if (paletteByRuntimeType.ContainsKey(span.VoxelType))
                continue;

            int blockIndex = span.VoxelType - 1;
            if ((uint)blockIndex >= (uint)_blocks.Count)
                throw new InvalidDataException($"Unknown block type in project: {span.VoxelType}.");
            if (palette.Count >= MaximumPaletteEntries)
                throw new InvalidDataException("The project uses too many block types.");

            ushort paletteIndex = checked((ushort)palette.Count);
            paletteByRuntimeType.Add(span.VoxelType, paletteIndex);
            palette.Add(_blocks[blockIndex].Id);
        }

        long runCount = snapshot.Storage.StoredRunCount;
        if (runCount > MaximumProjectRuns)
            throw new InvalidDataException("The project contains too many RLE runs.");

        destination.Write(BinaryProjectMagic);
        using var header = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true);
        header.Write(BinaryProjectVersion);
        header.Flush();

        using var compressed = new BrotliStream(destination, CompressionLevel.Optimal, leaveOpen: true);
        using var writer = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true);
        writer.Write(metadataBytes.Length);
        writer.Write(metadataBytes);
        writer.Write(palette.Count);
        foreach (string blockId in palette)
            WriteProjectString(writer, blockId);

        writer.Write(checked((int)runCount));
        foreach (RleVoxelSpan span in snapshot.Storage.EnumerateSpans())
        {
            writer.Write(span.X);
            writer.Write(span.Z);
            writer.Write(span.StartY);
            writer.Write(span.Length);
            writer.Write(paletteByRuntimeType[span.VoxelType]);
        }
        writer.Flush();
    }

    private ProjectDto ReadProjectFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> magic = stackalloc byte[4];
        int bytesRead = stream.Read(magic);
        stream.Position = 0;

        if (bytesRead != BinaryProjectMagic.Length || !magic.SequenceEqual(BinaryProjectMagic))
        {
            return JsonSerializer.Deserialize<ProjectDto>(stream, JsonOptions)
                   ?? throw new InvalidDataException("The project file is empty or invalid.");
        }

        using var header = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        ushort version = header.ReadUInt16();
        if (version != BinaryProjectVersion)
            throw new InvalidDataException($"Unsupported VoxelForge project version: {version}.");

        using var compressed = new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new BinaryReader(compressed, Encoding.UTF8, leaveOpen: true);

        int metadataLength = ReadBoundedCount(reader, MaximumProjectMetadataBytes, "metadata length");
        byte[] metadataBytes = reader.ReadBytes(metadataLength);
        if (metadataBytes.Length != metadataLength)
            throw new EndOfStreamException("The project metadata is incomplete.");
        var dto = JsonSerializer.Deserialize<ProjectDto>(metadataBytes, JsonOptions)
                  ?? throw new InvalidDataException("The project metadata is invalid.");

        int paletteCount = ReadBoundedCount(reader, MaximumPaletteEntries, "palette size");
        var palette = new string[paletteCount];
        var knownBlockIds = _blocks.Select(block => block.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < palette.Length; i++)
        {
            string id = ReadProjectString(reader);
            if (!knownBlockIds.Contains(id))
                throw new InvalidDataException($"This project uses an unknown block type: {id}.");
            palette[i] = id;
        }

        int runCount = ReadBoundedCount(reader, MaximumProjectRuns, "RLE run count");
        var blocks = new List<BlockDto>();
        long totalBlocks = 0;
        for (int i = 0; i < runCount; i++)
        {
            int x = reader.ReadInt32();
            int z = reader.ReadInt32();
            int startY = reader.ReadInt32();
            int length = reader.ReadInt32();
            ushort paletteIndex = reader.ReadUInt16();

            if (Math.Abs((long)x) > MaxHorizontalBlockCoordinate ||
                Math.Abs((long)z) > MaxHorizontalBlockCoordinate ||
                startY < 0 || length < 1 || length > RleVoxelStorage.ColumnHeight ||
                (long)startY + length > WorldHeight ||
                paletteIndex >= palette.Length)
                throw new InvalidDataException("The project contains an invalid voxel run.");

            totalBlocks += length;
            if (totalBlocks > MaximumProjectBlocks)
                throw new InvalidDataException("The project contains too many blocks.");

            string blockId = palette[paletteIndex];
            for (int offset = 0; offset < length; offset++)
            {
                blocks.Add(new BlockDto
                {
                    X = x,
                    Y = startY + offset,
                    Z = z,
                    Id = blockId
                });
            }
        }

        dto.Blocks = blocks;
        return dto;
    }

    private static int ReadBoundedCount(BinaryReader reader, int maximum, string fieldName)
    {
        int value = reader.ReadInt32();
        if (value < 0 || value > maximum)
            throw new InvalidDataException($"Invalid project {fieldName}.");
        return value;
    }

    private static void WriteProjectString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length is 0 or > 256)
            throw new InvalidDataException("A project palette entry has an invalid block ID.");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadProjectString(BinaryReader reader)
    {
        int length = ReadBoundedCount(reader, 256, "palette string length");
        if (length == 0)
            throw new InvalidDataException("A project palette entry has an empty block ID.");
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException("The project palette is incomplete.");
        return new UTF8Encoding(false, true).GetString(bytes);
    }
}
