using System.IO;
using System.Buffers.Binary;

namespace VoxelForge.Native;

/// <summary>
/// Stable, version-tolerant project representation of one compressed microvoxel region.
/// Material references are block IDs, never session-local runtime ushort IDs.
/// The fixed pattern arrays are base64-encoded byte arrays when serialized as JSON.
/// </summary>
internal sealed class MicroVoxelRegionArchiveRecord
{
    public MicroVoxelRegionBounds Bounds { get; set; }
    public MicroVoxelRegionKind Kind { get; set; }
    public string UniformMaterialId { get; set; } = "";
    public int PatternOriginX { get; set; }
    public int PatternOriginY { get; set; }
    public int PatternOriginZ { get; set; }
    public byte[] Occupancy { get; set; } = [];
    public string[] MaterialPalette { get; set; } = [];
    public byte[] MaterialIndices { get; set; } = [];
}

/// <summary>
/// Encodes descriptors compactly and validates an entire decoded set before it is
/// applied to a live world. A repeated pattern stores one 512-byte occupancy bitset,
/// a stable block-ID palette, and 4,096 little-endian 16-bit palette indexes.
/// </summary>
internal static class MicroVoxelRegionPersistenceCodec
{
    public const int MaximumRegionDescriptors = 1_000_000;
    private const int OccupancyByteCount = MicroVoxelRegionDescriptor.PatternWordCount * sizeof(ulong);
    private const int MaterialIndexByteCount = MicroVoxelRegionDescriptor.PatternCellCount * sizeof(ushort);

    public static MicroVoxelRegionArchiveRecord[] Capture(
        IReadOnlyList<MicroVoxelRegionDescriptor> descriptors,
        Func<ushort, string> materialIdSelector)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(materialIdSelector);
        if (descriptors.Count > MaximumRegionDescriptors)
            throw new InvalidDataException("The project contains too many compressed microvoxel regions.");

        var result = new MicroVoxelRegionArchiveRecord[descriptors.Count];
        for (int regionIndex = 0; regionIndex < descriptors.Count; regionIndex++)
        {
            MicroVoxelRegionDescriptor descriptor = descriptors[regionIndex]
                ?? throw new InvalidDataException("A compressed microvoxel region is null.");
            if (descriptor.Kind == MicroVoxelRegionKind.UniformMaterial)
            {
                string blockId = materialIdSelector(descriptor.UniformMaterialId);
                ValidateMaterialId(blockId);
                result[regionIndex] = new MicroVoxelRegionArchiveRecord
                {
                    Bounds = descriptor.Bounds,
                    Kind = MicroVoxelRegionKind.UniformMaterial,
                    UniformMaterialId = blockId
                };
                continue;
            }

            var occupancyWords = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
            var materialIds = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
            descriptor.CopyPatternTemplate(occupancyWords, materialIds);
            var paletteById = new Dictionary<ushort, ushort>();
            var palette = new List<string>();
            var occupancyBytes = new byte[OccupancyByteCount];
            var materialIndexBytes = new byte[MaterialIndexByteCount];

            for (int word = 0; word < occupancyWords.Length; word++)
                BinaryPrimitives.WriteUInt64LittleEndian(
                    occupancyBytes.AsSpan(word * sizeof(ulong), sizeof(ulong)), occupancyWords[word]);

            for (int cell = 0; cell < materialIds.Length; cell++)
            {
                if ((occupancyWords[cell >> 6] & (1UL << (cell & 63))) == 0)
                    continue;

                ushort materialId = materialIds[cell];
                if (materialId == 0)
                    throw new InvalidDataException("An occupied pattern cell has no material.");
                if (!paletteById.TryGetValue(materialId, out ushort paletteIndex))
                {
                    string blockId = materialIdSelector(materialId);
                    ValidateMaterialId(blockId);
                    if (palette.Count >= MicroVoxelRegionDescriptor.PatternCellCount)
                        throw new InvalidDataException("A repeated microvoxel pattern has too many materials.");
                    paletteIndex = checked((ushort)palette.Count);
                    paletteById.Add(materialId, paletteIndex);
                    palette.Add(blockId);
                }

                BinaryPrimitives.WriteUInt16LittleEndian(
                    materialIndexBytes.AsSpan(cell * sizeof(ushort), sizeof(ushort)), paletteIndex);
            }

            if (palette.Count == 0)
                throw new InvalidDataException("An empty repeated pattern cannot be persisted as a region.");

            result[regionIndex] = new MicroVoxelRegionArchiveRecord
            {
                Bounds = descriptor.Bounds,
                Kind = MicroVoxelRegionKind.RepeatedPattern,
                PatternOriginX = descriptor.PatternOriginX,
                PatternOriginY = descriptor.PatternOriginY,
                PatternOriginZ = descriptor.PatternOriginZ,
                Occupancy = occupancyBytes,
                MaterialPalette = palette.ToArray(),
                MaterialIndices = materialIndexBytes
            };
        }

        return result;
    }

    public static MicroVoxelRegionDescriptor[] Restore(
        IReadOnlyList<MicroVoxelRegionArchiveRecord>? records,
        Func<string, ushort> materialIdResolver)
    {
        ArgumentNullException.ThrowIfNull(materialIdResolver);
        if (records is null || records.Count == 0)
            return Array.Empty<MicroVoxelRegionDescriptor>();
        if (records.Count > MaximumRegionDescriptors)
            throw new InvalidDataException("The project contains too many compressed microvoxel regions.");

        var descriptors = new MicroVoxelRegionDescriptor[records.Count];
        for (int regionIndex = 0; regionIndex < records.Count; regionIndex++)
        {
            MicroVoxelRegionArchiveRecord record = records[regionIndex]
                ?? throw new InvalidDataException("A compressed microvoxel region record is null.");
            try
            {
                record.Bounds.Validate();
                MicroVoxelRegionDescriptor descriptor;
                switch (record.Kind)
                {
                    case MicroVoxelRegionKind.UniformMaterial:
                    {
                        if (record.UniformMaterialId is null)
                            throw new InvalidDataException("A uniform region has no material ID.");
                        ushort materialId = ResolveMaterial(record.UniformMaterialId, materialIdResolver);
                        descriptor = MicroVoxelRegionDescriptor.Uniform(record.Bounds, materialId);
                        break;
                    }
                    case MicroVoxelRegionKind.RepeatedPattern:
                    {
                        if (record.Occupancy is null || record.Occupancy.Length != OccupancyByteCount)
                            throw new InvalidDataException("A repeated region has an invalid occupancy payload.");
                        if (record.MaterialIndices is null || record.MaterialIndices.Length != MaterialIndexByteCount)
                            throw new InvalidDataException("A repeated region has an invalid material-index payload.");
                        if (record.MaterialPalette is null ||
                            record.MaterialPalette.Length is < 1 or > MicroVoxelRegionDescriptor.PatternCellCount)
                            throw new InvalidDataException("A repeated region has an invalid material palette.");

                        ushort[] resolvedPalette = new ushort[record.MaterialPalette.Length];
                        var uniqueMaterialIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (int index = 0; index < record.MaterialPalette.Length; index++)
                        {
                            string blockId = record.MaterialPalette[index];
                            ValidateMaterialId(blockId);
                            if (!uniqueMaterialIds.Add(blockId))
                                throw new InvalidDataException("A repeated region's material palette contains duplicates.");
                            resolvedPalette[index] = ResolveMaterial(blockId, materialIdResolver);
                        }

                        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
                        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
                        for (int word = 0; word < occupancy.Length; word++)
                            occupancy[word] = BinaryPrimitives.ReadUInt64LittleEndian(
                                record.Occupancy.AsSpan(word * sizeof(ulong), sizeof(ulong)));

                        bool hasOccupiedCell = false;
                        for (int cell = 0; cell < materials.Length; cell++)
                        {
                            bool occupied = (occupancy[cell >> 6] & (1UL << (cell & 63))) != 0;
                            ushort paletteIndex = BinaryPrimitives.ReadUInt16LittleEndian(
                                record.MaterialIndices.AsSpan(cell * sizeof(ushort), sizeof(ushort)));
                            if (!occupied)
                            {
                                if (paletteIndex != 0)
                                    throw new InvalidDataException("An empty pattern cell has a material index.");
                                continue;
                            }
                            if (paletteIndex >= resolvedPalette.Length)
                                throw new InvalidDataException("An occupied pattern cell references an invalid material palette entry.");
                            materials[cell] = resolvedPalette[paletteIndex];
                            hasOccupiedCell = true;
                        }
                        if (!hasOccupiedCell)
                            throw new InvalidDataException("An empty repeated pattern must not be persisted as a region.");

                        descriptor = MicroVoxelRegionDescriptor.Repeated(
                            record.Bounds,
                            record.PatternOriginX, record.PatternOriginY, record.PatternOriginZ,
                            occupancy, materials);
                        break;
                    }
                    default:
                        throw new InvalidDataException($"Unsupported microvoxel region kind: {(byte)record.Kind}.");
                }

                descriptors[regionIndex] = descriptor;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is ArgumentException or OverflowException or InvalidOperationException)
            {
                throw new InvalidDataException(
                    $"Compressed microvoxel region {regionIndex} is invalid: {exception.Message}", exception);
            }
        }

        // Older saves can hold split regions without a single cell.
        descriptors = descriptors.Where(descriptor => descriptor.CountOccupied(descriptor.Bounds) > 0).ToArray();

        try
        {
            // Validate the full set once before it is applied to live storage.
            // The store checks single-page groups and large cuboids separately.
            new MicroVoxelRegionStore().ReplaceAll(descriptors);
        }
        catch (Exception exception) when (
            exception is ArgumentException or OverflowException or InvalidOperationException)
        {
            throw new InvalidDataException(
                $"The compressed microvoxel region set is invalid: {exception.Message}", exception);
        }

        return descriptors;
    }

    private static ushort ResolveMaterial(string blockId, Func<string, ushort> resolver)
    {
        ValidateMaterialId(blockId);
        ushort id = resolver(blockId);
        if (id == 0)
            throw new InvalidDataException($"Material '{blockId}' resolved to the reserved empty material ID.");
        return id;
    }

    private static void ValidateMaterialId(string? blockId)
    {
        if (string.IsNullOrWhiteSpace(blockId) || blockId.Length > 256)
            throw new InvalidDataException("A compressed region contains an invalid stable material ID.");
    }
}
