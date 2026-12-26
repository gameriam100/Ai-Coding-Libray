using System.IO;
using System.Text.Json;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void WriteBinaryProject(Stream destination, ProjectDto metadata, RleVoxelWorld.Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(snapshot);

        MicroVoxelRegionArchiveRecord[] microVoxelRegions =
            metadata.MicroVoxelRegions?.ToArray() ?? Array.Empty<MicroVoxelRegionArchiveRecord>();
        // Keep large descriptor arrays out of the legacy JSON metadata block.
        // The versioned binary section is streamed through the archive's Brotli
        // container and remains part of the same atomic project file.
        metadata.MicroVoxelRegions = [];
        byte[] metadataBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);
        var palette = new List<string>();
        var paletteByRuntimeType = new Dictionary<ushort, ushort>();
        var runs = new List<BinaryProjectRun>();
        foreach (RleVoxelSpan span in snapshot.Storage.EnumerateSpans())
        {
            if (!paletteByRuntimeType.TryGetValue(span.VoxelType, out ushort paletteIndex))
            {
                int blockIndex = span.VoxelType - 1;
                if ((uint)blockIndex >= (uint)_blocks.Count)
                    throw new InvalidDataException($"Unknown block type in project: {span.VoxelType}.");
                if (palette.Count >= BinaryProjectArchiveCodec.MaximumPaletteEntries)
                    throw new InvalidDataException("The project uses too many block types.");
                paletteIndex = checked((ushort)palette.Count);
                paletteByRuntimeType.Add(span.VoxelType, paletteIndex);
                palette.Add(_blocks[blockIndex].Id);
            }
            runs.Add(new BinaryProjectRun(span.X, span.Z, span.StartY, span.Length, paletteIndex));
        }
        BinaryProjectArchiveCodec.Write(destination,
            new BinaryProjectArchive(metadataBytes, palette, runs, microVoxelRegions));
    }

    private ProjectDto ReadProjectFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> magic = stackalloc byte[4];
        int bytesRead = stream.Read(magic);
        stream.Position = 0;
        if (bytesRead != 4 || !magic.SequenceEqual("VXFP"u8))
            return JsonSerializer.Deserialize<ProjectDto>(stream, JsonOptions)
                   ?? throw new InvalidDataException("The project file is empty or invalid.");

        var knownBlockIds = _blocks.Select(block => block.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        BinaryProjectArchive archive = BinaryProjectArchiveCodec.Read(
            stream, MaxHorizontalBlockCoordinate, WorldHeight,
            metadata =>
            {
                // A file from another session or PC brings its own custom blocks.
                knownBlockIds.UnionWith(BinaryProjectArchiveCodec.DefinedBlockIds(metadata));
                return id => BlockIds.CanResolve(id, knownBlockIds.Contains);
            });
        var dto = JsonSerializer.Deserialize<ProjectDto>(archive.Metadata, JsonOptions)
                  ?? throw new InvalidDataException("The project metadata is invalid.");
        var blocks = new List<BlockDto>();
        foreach (BinaryProjectRun run in archive.Runs)
        {
            string blockId = archive.Palette[run.PaletteIndex];
            for (int offset = 0; offset < run.Length; offset++)
                blocks.Add(new BlockDto { X = run.X, Y = run.StartY + offset, Z = run.Z, Id = blockId });
        }
        dto.Blocks = blocks;
        dto.MicroVoxelRegions = archive.MicroVoxelRegions?.ToList() ?? [];
        return dto;
    }
}
