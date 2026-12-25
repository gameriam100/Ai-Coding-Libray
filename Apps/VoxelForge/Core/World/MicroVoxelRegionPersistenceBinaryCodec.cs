using System.IO.Compression;
using System.IO;

namespace VoxelForge.Native;

/// <summary>
/// Compact stream codec for compressed-region records. Callers can place the stream
/// inside the project's existing Brotli container or in a standalone Brotli sidecar.
/// It avoids routing potentially large page sets through the 64 MB JSON metadata field.
/// </summary>
internal static class MicroVoxelRegionPersistenceBinaryCodec
{
    public const long MaximumUncompressedPayloadBytes = 1L << 30;
    private const int MaximumStringBytes = 256;
    private const int OccupancyBytes = MicroVoxelRegionDescriptor.PatternWordCount * sizeof(ulong);
    private const int MaterialIndexBytes = MicroVoxelRegionDescriptor.PatternCellCount * sizeof(ushort);

    private static readonly byte[] SidecarMagic = "VXMR"u8.ToArray();
    private const ushort SidecarVersion = 1;

    public static void WriteSidecar(
        Stream destination,
        IReadOnlyList<MicroVoxelRegionArchiveRecord>? records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("Destination stream is not writable.", nameof(destination));
        destination.Write(SidecarMagic);
        using var header = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true);
        header.Write(SidecarVersion);
        header.Flush();
        using var compressed = new BrotliStream(destination, CompressionLevel.Optimal, leaveOpen: true);
        using var writer = new BinaryWriter(compressed, System.Text.Encoding.UTF8, leaveOpen: true);
        Write(writer, records, cancellationToken);
        writer.Flush();
    }

    public static MicroVoxelRegionArchiveRecord[] ReadSidecar(
        Stream source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var header = new BinaryReader(source, System.Text.Encoding.UTF8, leaveOpen: true);
        byte[] magic = header.ReadBytes(SidecarMagic.Length);
        if (!magic.SequenceEqual(SidecarMagic))
            throw new InvalidDataException("Invalid autosave microvoxel-region signature.");
        ushort version = header.ReadUInt16();
        if (version != SidecarVersion)
            throw new InvalidDataException($"Unsupported autosave microvoxel-region version: {version}.");

        using var compressed = new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new BinaryReader(compressed, System.Text.Encoding.UTF8, leaveOpen: true);
        MicroVoxelRegionArchiveRecord[] records = Read(reader, cancellationToken);
        if (compressed.ReadByte() != -1)
            throw new InvalidDataException("The autosave microvoxel-region sidecar has trailing data.");
        return records;
    }

    public static void Write(
        BinaryWriter writer,
        IReadOnlyList<MicroVoxelRegionArchiveRecord>? records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        records ??= Array.Empty<MicroVoxelRegionArchiveRecord>();
        if (records.Count > MicroVoxelRegionPersistenceCodec.MaximumRegionDescriptors)
            throw new InvalidDataException("The project contains too many compressed microvoxel regions.");

        writer.Write(records.Count);
        long payloadBytes = sizeof(int);
        for (int recordIndex = 0; recordIndex < records.Count; recordIndex++)
        {
            if ((recordIndex & 0x3F) == 0) cancellationToken.ThrowIfCancellationRequested();
            MicroVoxelRegionArchiveRecord record = records[recordIndex];
            if (record is null) throw new InvalidDataException("A compressed region archive record is null.");
            record.Bounds.Validate();
            writer.Write((byte)record.Kind);
            WriteBounds(writer, record.Bounds);
            payloadBytes = checked(payloadBytes + 1L + 6L * sizeof(int));

            switch (record.Kind)
            {
                case MicroVoxelRegionKind.UniformMaterial:
                    WriteString(writer, record.UniformMaterialId);
                    payloadBytes = checked(payloadBytes + StringByteCount(record.UniformMaterialId));
                    break;
                case MicroVoxelRegionKind.RepeatedPattern:
                    if (record.Occupancy is null || record.Occupancy.Length != OccupancyBytes)
                        throw new InvalidDataException("A repeated region has an invalid occupancy payload.");
                    if (record.MaterialIndices is null || record.MaterialIndices.Length != MaterialIndexBytes)
                        throw new InvalidDataException("A repeated region has an invalid material-index payload.");
                    if (record.MaterialPalette is null ||
                        record.MaterialPalette.Length is < 1 or > MicroVoxelRegionDescriptor.PatternCellCount)
                        throw new InvalidDataException("A repeated region has an invalid material palette.");

                    writer.Write(record.PatternOriginX);
                    writer.Write(record.PatternOriginY);
                    writer.Write(record.PatternOriginZ);
                    writer.Write(record.Occupancy);
                    writer.Write(record.MaterialPalette.Length);
                    foreach (string materialId in record.MaterialPalette)
                        WriteString(writer, materialId);
                    writer.Write(record.MaterialIndices);
                    long repeatedBytes = checked(
                        3L * sizeof(int) + OccupancyBytes + sizeof(int) + MaterialIndexBytes);
                    foreach (string materialId in record.MaterialPalette)
                        repeatedBytes = checked(repeatedBytes + StringByteCount(materialId));
                    payloadBytes = checked(payloadBytes + repeatedBytes);
                    break;
                default:
                    throw new InvalidDataException($"Unsupported microvoxel region kind: {(byte)record.Kind}.");
            }

            if (payloadBytes > MaximumUncompressedPayloadBytes)
                throw new InvalidDataException("The compressed-region archive exceeds its uncompressed size limit.");
        }
    }

    public static MicroVoxelRegionArchiveRecord[] Read(
        BinaryReader reader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        int count = ReadCount(reader, MicroVoxelRegionPersistenceCodec.MaximumRegionDescriptors, "region count");
        var records = new MicroVoxelRegionArchiveRecord[count];
        long payloadBytes = sizeof(int);

        for (int index = 0; index < count; index++)
        {
            if ((index & 0x3F) == 0) cancellationToken.ThrowIfCancellationRequested();
            MicroVoxelRegionKind kind = (MicroVoxelRegionKind)reader.ReadByte();
            MicroVoxelRegionBounds bounds = ReadBounds(reader);
            payloadBytes = checked(payloadBytes + 1L + 6L * sizeof(int));
            var record = new MicroVoxelRegionArchiveRecord { Kind = kind, Bounds = bounds };

            switch (kind)
            {
                case MicroVoxelRegionKind.UniformMaterial:
                    record.UniformMaterialId = ReadString(reader);
                    payloadBytes = checked(payloadBytes + StringByteCount(record.UniformMaterialId));
                    break;
                case MicroVoxelRegionKind.RepeatedPattern:
                    record.PatternOriginX = reader.ReadInt32();
                    record.PatternOriginY = reader.ReadInt32();
                    record.PatternOriginZ = reader.ReadInt32();
                    record.Occupancy = ReadExact(reader, OccupancyBytes, "repeated occupancy");
                    int paletteCount = ReadCount(reader, MicroVoxelRegionDescriptor.PatternCellCount, "material palette size");
                    if (paletteCount == 0)
                        throw new InvalidDataException("A repeated region has an empty material palette.");
                    record.MaterialPalette = new string[paletteCount];
                    for (int paletteIndex = 0; paletteIndex < paletteCount; paletteIndex++)
                        record.MaterialPalette[paletteIndex] = ReadString(reader);
                    record.MaterialIndices = ReadExact(reader, MaterialIndexBytes, "repeated material indexes");

                    long repeatedBytes = checked(
                        3L * sizeof(int) + OccupancyBytes + sizeof(int) + MaterialIndexBytes);
                    foreach (string materialId in record.MaterialPalette)
                        repeatedBytes = checked(repeatedBytes + StringByteCount(materialId));
                    payloadBytes = checked(payloadBytes + repeatedBytes);
                    break;
                default:
                    throw new InvalidDataException($"Unsupported microvoxel region kind: {(byte)kind}.");
            }

            if (payloadBytes > MaximumUncompressedPayloadBytes)
                throw new InvalidDataException("The compressed-region archive exceeds its uncompressed size limit.");
            records[index] = record;
        }

        return records;
    }

    private static void WriteBounds(BinaryWriter writer, MicroVoxelRegionBounds bounds)
    {
        writer.Write(bounds.MinX); writer.Write(bounds.MinY); writer.Write(bounds.MinZ);
        writer.Write(bounds.MaxX); writer.Write(bounds.MaxY); writer.Write(bounds.MaxZ);
    }

    private static MicroVoxelRegionBounds ReadBounds(BinaryReader reader)
    {
        var bounds = new MicroVoxelRegionBounds(
            reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
            reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        bounds.Validate();
        return bounds;
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumStringBytes)
            throw new InvalidDataException("A compressed-region material ID is invalid.");
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(value);
        if (bytes.Length is < 1 or > MaximumStringBytes)
            throw new InvalidDataException("A compressed-region material ID is too long.");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadString(BinaryReader reader)
    {
        int length = ReadCount(reader, MaximumStringBytes, "material ID length");
        if (length == 0) throw new InvalidDataException("A compressed-region material ID is empty.");
        byte[] bytes = ReadExact(reader, length, "material ID");
        return new System.Text.UTF8Encoding(false, true).GetString(bytes);
    }

    private static int ReadCount(BinaryReader reader, int maximum, string name)
    {
        int value = reader.ReadInt32();
        if (value < 0 || value > maximum)
            throw new InvalidDataException($"Invalid compressed-region {name}.");
        return value;
    }

    private static byte[] ReadExact(BinaryReader reader, int length, string description)
    {
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException($"The compressed-region {description} payload is incomplete.");
        return bytes;
    }

    private static long StringByteCount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumStringBytes)
            throw new InvalidDataException("A compressed-region material ID is invalid.");
        int bytes = System.Text.Encoding.UTF8.GetByteCount(value);
        if (bytes is < 1 or > MaximumStringBytes)
            throw new InvalidDataException("A compressed-region material ID is too long.");
        return checked(sizeof(int) + bytes);
    }
}
