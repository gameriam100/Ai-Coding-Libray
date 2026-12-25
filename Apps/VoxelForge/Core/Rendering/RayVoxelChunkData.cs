using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>
/// Compact CPU-side payload for the GPU voxel-ray renderer.
/// Material code zero is empty, one selects the instance palette, and higher
/// values select relative material layers. Legacy 16³ pages use 8-bit storage;
/// dense 64³ regions pack codes at 1, 2, 4, or 8 bits and carry 2³/8³ summaries.
/// </summary>
internal sealed class RayVoxelShape
{
    public const int Size = 16;
    public const int VoxelCount = Size * Size * Size;

    private readonly byte[] _voxels;
    private readonly byte[] _coarseOccupancy;
    private readonly byte[] _fineOccupancy;
    private readonly byte[] _blockLighting;

    public ReadOnlyMemory<byte> Voxels => _voxels;
    public ReadOnlyMemory<byte> CoarseOccupancy => _coarseOccupancy;
    public ReadOnlyMemory<byte> FineOccupancy => _fineOccupancy;
    public ReadOnlyMemory<byte> BlockLighting => _blockLighting;
    public bool HasBlockLighting => _blockLighting.Length != 0;
    public int Dimension { get; }
    public int MaterialBits { get; }
    public int VoxelsPerByte => 8 / MaterialBits;
    public int StorageWidth => Dimension / VoxelsPerByte;
    public bool IsHierarchical => Dimension == HierarchicalSize;
    public long UploadBytes => (long)_voxels.Length + _coarseOccupancy.Length +
        _fineOccupancy.Length + _blockLighting.Length;
    public bool IsEmpty { get; }
    public int OccupiedVoxelCount { get; }
    public string[] MaterialIds { get; }

    public RayVoxelShape(ReadOnlySpan<bool> occupancy, ReadOnlySpan<byte> materials = default,
        string[]? materialIds = null, ReadOnlySpan<byte> blockLighting = default)
    {
        if (occupancy.Length != VoxelCount)
            throw new ArgumentException($"Ray voxel shapes must contain exactly {VoxelCount} occupancy values.", nameof(occupancy));
        if (!materials.IsEmpty && materials.Length != VoxelCount)
            throw new ArgumentException($"Material data must contain exactly {VoxelCount} values.", nameof(materials));
        if (!blockLighting.IsEmpty && blockLighting.Length != VoxelCount * 4)
            throw new ArgumentException($"Chunk-block lighting must contain exactly {VoxelCount * 4} RGBA bytes.", nameof(blockLighting));

        Dimension = Size;
        MaterialBits = 8;
        _voxels = new byte[VoxelCount];
        _coarseOccupancy = Array.Empty<byte>();
        _fineOccupancy = Array.Empty<byte>();
        _blockLighting = blockLighting.ToArray();
        int occupied = 0;
        for (int i = 0; i < VoxelCount; i++)
        {
            if (!occupancy[i]) continue;
            // Reserve zero for empty space. Preserve the full non-zero byte range.
            byte material = materials.IsEmpty ? (byte)1 : materials[i];
            _voxels[i] = material == 0 ? (byte)1 : material;
            occupied++;
        }

        OccupiedVoxelCount = occupied;
        IsEmpty = occupied == 0;
        MaterialIds = materialIds is { Length: > 0 } ? (string[])materialIds.Clone() : Array.Empty<string>();
    }

    private RayVoxelShape(
        byte[] packedMaterials,
        byte[] coarseOccupancy,
        byte[] fineOccupancy,
        int occupiedVoxelCount,
        int materialBits)
    {
        Dimension = HierarchicalSize;
        MaterialBits = materialBits;
        _voxels = packedMaterials;
        _coarseOccupancy = coarseOccupancy;
        _fineOccupancy = fineOccupancy;
        _blockLighting = Array.Empty<byte>();
        OccupiedVoxelCount = occupiedVoxelCount;
        IsEmpty = occupiedVoxelCount == 0;
        MaterialIds = Array.Empty<string>();
    }

    public const int HierarchicalSize = 64;
    public const int HierarchicalVoxelCount = HierarchicalSize * HierarchicalSize * HierarchicalSize;

    /// <summary>
    /// Creates a 64³ microvoxel region texture and its 2³/8³ occupancy summaries.
    /// Each summary byte is one when its corresponding parent group contains
    /// at least one occupied fine voxel. All arrays use X-fastest, then Z, then Y.
    /// </summary>
    public static RayVoxelShape CreateHierarchicalRegion(ReadOnlySpan<byte> voxelMaterials)
    {
        if (voxelMaterials.Length != HierarchicalVoxelCount)
            throw new ArgumentException(
                $"Hierarchical regions must contain exactly {HierarchicalVoxelCount} material values.",
                nameof(voxelMaterials));

        byte[] materials = voxelMaterials.ToArray();
        var coarse = new byte[2 * 2 * 2];
        var fine = new byte[8 * 8 * 8];
        int occupied = 0;
        byte maximumMaterial = 0;
        for (int y = 0; y < HierarchicalSize; y++)
        for (int z = 0; z < HierarchicalSize; z++)
        for (int x = 0; x < HierarchicalSize; x++)
        {
            byte material = materials[x + HierarchicalSize * (z + HierarchicalSize * y)];
            maximumMaterial = Math.Max(maximumMaterial, material);
            if (material == 0)
                continue;

            coarse[(x >> 5) + 2 * ((z >> 5) + 2 * (y >> 5))] = 1;
            fine[(x >> 3) + 8 * ((z >> 3) + 8 * (y >> 3))] = 1;
            occupied++;
        }

        int materialBits = maximumMaterial <= 1 ? 1 :
            maximumMaterial <= 3 ? 2 :
            maximumMaterial <= 15 ? 4 : 8;
        int voxelsPerByte = 8 / materialBits;
        var packed = new byte[HierarchicalVoxelCount / voxelsPerByte];
        for (int index = 0; index < materials.Length; index++)
        {
            byte material = materials[index];
            int packedIndex = index / voxelsPerByte;
            int shift = (index % voxelsPerByte) * materialBits;
            packed[packedIndex] |= (byte)(material << shift);
        }

        return new RayVoxelShape(packed, coarse, fine, occupied, materialBits);
    }

    public bool IsCoarseCellOccupied(int x, int y, int z)
    {
        if ((uint)x >= (uint)Dimension || (uint)y >= (uint)Dimension || (uint)z >= (uint)Dimension)
            return false;
        if (!IsHierarchical) return IsVoxelOccupied(x, y, z);
        return _coarseOccupancy[(x >> 5) + 2 * ((z >> 5) + 2 * (y >> 5))] != 0;
    }

    public bool IsFineCellOccupied(int x, int y, int z)
    {
        if ((uint)x >= (uint)Dimension || (uint)y >= (uint)Dimension || (uint)z >= (uint)Dimension)
            return false;
        if (!IsHierarchical) return IsVoxelOccupied(x, y, z);
        return _fineOccupancy[(x >> 3) + 8 * ((z >> 3) + 8 * (y >> 3))] != 0;
    }

    public bool IsVoxelOccupied(int x, int y, int z) => GetVoxel(x, y, z) != 0;

    public byte GetVoxel(int x, int y, int z)
    {
        if ((uint)x >= (uint)Dimension || (uint)y >= (uint)Dimension || (uint)z >= (uint)Dimension)
            return 0;
        int index = x + Dimension * (z + Dimension * y);
        int packedIndex = index / VoxelsPerByte;
        int shift = (index % VoxelsPerByte) * MaterialBits;
        int mask = (1 << MaterialBits) - 1;
        return (byte)((_voxels[packedIndex] >> shift) & mask);
    }

    public static RayVoxelShape CreateCube()
    {
        var occupancy = new bool[VoxelCount];
        Array.Fill(occupancy, true);
        return new RayVoxelShape(occupancy);
    }
}

/// <summary>
/// Compact, chunk-local placement consumed by the future GPU instance stream.
/// Coordinates are byte-sized because chunk dimensions are smaller than 256.
/// </summary>
internal static class RayVoxelInstanceFlags
{
    public const byte MicroVoxel = 1;
    public const byte HierarchicalMicroVoxelRegion = 2;
    public const byte ChunkBlockVolume = 4;
}

internal readonly record struct RayVoxelInstance(byte X, byte Y, byte Z, ushort Palette,
    ushort ShapeIndex, byte Sunlight, byte BlockLight, byte Flags,
    byte SunlightTop = 255, byte SunlightBottom = 255, byte SunlightPositiveX = 255,
    byte SunlightNegativeX = 255, byte SunlightPositiveZ = 255, byte SunlightNegativeZ = 255);

/// <summary>
/// Immutable worker-thread output for one chunk's ray-renderable blocks.
/// Shape indices address Shapes; instance positions are local to the chunk.
/// </summary>
internal sealed class RayVoxelChunkData
{
    public static RayVoxelChunkData Empty { get; } =
        new(Array.Empty<RayVoxelShape>(), Array.Empty<RayVoxelInstance>());

    public RayVoxelShape[] Shapes { get; }
    public RayVoxelInstance[] Instances { get; }
    public int BlockInstanceCount { get; }
    public int MicroVoxelInstanceCount { get; }
    public bool IsEmpty => Instances.Length == 0;
    public long UploadBytes
    {
        get
        {
            long bytes = checked((long)Instances.Length * 15L);
            foreach (RayVoxelShape shape in Shapes)
                bytes = checked(bytes + shape.UploadBytes);
            return bytes;
        }
    }

    public RayVoxelChunkData(RayVoxelShape[] shapes, RayVoxelInstance[] instances)
    {
        Shapes = shapes ?? throw new ArgumentNullException(nameof(shapes));
        Instances = instances ?? throw new ArgumentNullException(nameof(instances));
        if (shapes.Length > ushort.MaxValue + 1)
            throw new ArgumentOutOfRangeException(nameof(shapes), "A chunk cannot reference more than 65,536 unique ray voxel shapes.");

        int blockInstanceCount = 0;
        int microVoxelInstanceCount = 0;
        foreach (RayVoxelInstance instance in instances)
        {
            if (instance.ShapeIndex >= shapes.Length)
                throw new ArgumentException("An instance references a shape index that is not present in the shape table.", nameof(instances));

            if ((instance.Flags & (RayVoxelInstanceFlags.MicroVoxel |
                RayVoxelInstanceFlags.HierarchicalMicroVoxelRegion)) != 0)
                microVoxelInstanceCount++;
            else
                blockInstanceCount++;
        }

        BlockInstanceCount = blockInstanceCount;
        MicroVoxelInstanceCount = microVoxelInstanceCount;
    }
}

/// <summary>
/// Reusable builder for chunk snapshots. Repeated placements of the same
/// block definition share one shape-table entry rather than duplicating payloads.
/// </summary>
internal sealed class RayVoxelChunkDataBuilder
{
    private readonly Dictionary<string, ushort> _shapeIndices = new(StringComparer.Ordinal);
    private readonly List<RayVoxelShape> _shapes = new();
    private readonly List<RayVoxelInstance> _instances = new();

    public void Add(string blockId, int x, int y, int z, ReadOnlySpan<bool> occupancy,
        ReadOnlySpan<byte> materials = default, ushort palette = 0,
        byte sunlight = 255, byte blockLight = 0, byte flags = 0,
        string? shapeKey = null, string[]? materialIds = null,
        byte sunlightTop = 255, byte sunlightBottom = 255,
        byte sunlightPositiveX = 255, byte sunlightNegativeX = 255,
        byte sunlightPositiveZ = 255, byte sunlightNegativeZ = 255,
        ReadOnlySpan<byte> blockLighting = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blockId);
        string cacheKey = shapeKey ?? blockId;
        if ((uint)x > byte.MaxValue || (uint)y > byte.MaxValue || (uint)z > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(x), "Ray voxel coordinates must fit in one byte.");

        if (!_shapeIndices.TryGetValue(cacheKey, out ushort shapeIndex))
        {
            if (_shapes.Count > ushort.MaxValue)
                throw new InvalidOperationException("A chunk contains more than 65,536 unique ray voxel shapes.");
            shapeIndex = (ushort)_shapes.Count;
            _shapeIndices.Add(cacheKey, shapeIndex);
            _shapes.Add(new RayVoxelShape(occupancy, materials, materialIds, blockLighting));
        }

        _instances.Add(new RayVoxelInstance((byte)x, (byte)y, (byte)z,
            palette, shapeIndex, sunlight, blockLight, flags,
            sunlightTop, sunlightBottom, sunlightPositiveX, sunlightNegativeX,
            sunlightPositiveZ, sunlightNegativeZ));
    }

    public void AddHierarchicalRegion(
        int x, int y, int z,
        ReadOnlySpan<byte> voxelMaterials,
        ushort palette,
        byte blockLight,
        string shapeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shapeKey);
        if (voxelMaterials.Length != RayVoxelShape.HierarchicalVoxelCount)
            throw new ArgumentException("Hierarchical region data must contain exactly 64³ material values.", nameof(voxelMaterials));
        if ((uint)x > byte.MaxValue || (uint)y > byte.MaxValue || (uint)z > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(x), "Hierarchical region coordinates must fit in one byte.");

        if (!_shapeIndices.TryGetValue(shapeKey, out ushort shapeIndex))
        {
            if (_shapes.Count > ushort.MaxValue)
                throw new InvalidOperationException("A chunk contains more than 65,536 unique ray voxel shapes.");
            shapeIndex = (ushort)_shapes.Count;
            _shapeIndices.Add(shapeKey, shapeIndex);
            _shapes.Add(RayVoxelShape.CreateHierarchicalRegion(voxelMaterials));
        }

        _instances.Add(new RayVoxelInstance(
            (byte)x, (byte)y, (byte)z, palette, shapeIndex,
            255, blockLight, RayVoxelInstanceFlags.HierarchicalMicroVoxelRegion));
    }

    public RayVoxelChunkData Build()
    {
        if (_instances.Count == 0) return RayVoxelChunkData.Empty;
        return new RayVoxelChunkData(_shapes.ToArray(), _instances.ToArray());
    }
}
