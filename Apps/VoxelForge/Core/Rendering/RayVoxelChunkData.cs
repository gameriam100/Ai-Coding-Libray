using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>
/// Compact CPU-side payload for the unified GPU voxel-ray renderer.
/// The fine 16³ texture stores one byte per voxel: zero is empty, one selects
/// the instance palette, and higher values select relative material layers.
/// Two additional occupancy-only textures summarize 2³ and 8³ parent cells.
/// All three textures use X-fastest, then Z, then Y layout.
/// </summary>
internal sealed class RayVoxelShape
{
    public const int Size = 16;
    public const int VoxelCount = Size * Size * Size;

    private readonly byte[] _voxels;
    private readonly byte[] _twoCellOccupancy;
    private readonly byte[] _eightCellOccupancy;

    public const int TwoCellSize = Size / 2;
    public const int TwoCellCount = TwoCellSize * TwoCellSize * TwoCellSize;
    public const int EightCellSize = Size / 8;
    public const int EightCellCount = EightCellSize * EightCellSize * EightCellSize;
    public const int HierarchyBytes = VoxelCount + TwoCellCount + EightCellCount;

    public ReadOnlyMemory<byte> Voxels => _voxels;
    public ReadOnlyMemory<byte> TwoCellOccupancy => _twoCellOccupancy;
    public ReadOnlyMemory<byte> EightCellOccupancy => _eightCellOccupancy;
    public bool IsEmpty { get; }
    public int OccupiedVoxelCount { get; }
    public string[] MaterialIds { get; }
    public long UploadBytes => HierarchyBytes;

    public RayVoxelShape(ReadOnlySpan<bool> occupancy, ReadOnlySpan<byte> materials = default, string[]? materialIds = null)
    {
        if (occupancy.Length != VoxelCount)
            throw new ArgumentException($"Ray voxel shapes must contain exactly {VoxelCount} occupancy values.", nameof(occupancy));
        if (!materials.IsEmpty && materials.Length != VoxelCount)
            throw new ArgumentException($"Material data must contain exactly {VoxelCount} values.", nameof(materials));

        _voxels = new byte[VoxelCount];
        _twoCellOccupancy = new byte[TwoCellCount];
        _eightCellOccupancy = new byte[EightCellCount];
        int occupied = 0;
        for (int y = 0; y < Size; y++)
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            int index = x + Size * (z + Size * y);
            if (!occupancy[index]) continue;

            // Reserve zero for empty space. Preserve the full non-zero byte range.
            byte material = materials.IsEmpty ? (byte)1 : materials[index];
            _voxels[index] = material == 0 ? (byte)1 : material;
            _twoCellOccupancy[(x >> 1) + TwoCellSize * ((z >> 1) + TwoCellSize * (y >> 1))] = 255;
            _eightCellOccupancy[(x >> 3) + EightCellSize * ((z >> 3) + EightCellSize * (y >> 3))] = 255;
            occupied++;
        }

        OccupiedVoxelCount = occupied;
        IsEmpty = occupied == 0;
        MaterialIds = materialIds is { Length: > 0 } ? (string[])materialIds.Clone() : Array.Empty<string>();
    }

    public byte GetVoxel(int x, int y, int z)
    {
        if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size)
            return 0;
        return _voxels[x + Size * (z + Size * y)];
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
}

internal readonly record struct RayVoxelInstance(byte X, byte Y, byte Z, ushort Palette,
    ushort ShapeIndex, byte Sunlight, byte BlockLight, byte Flags,
    byte SunlightTop = 255, byte SunlightBottom = 255, byte SunlightPositiveX = 255,
    byte SunlightNegativeX = 255, byte SunlightPositiveZ = 255, byte SunlightNegativeZ = 255);

/// <summary>
/// Immutable worker-thread output for one render chunk's DDA proxies.
/// Shape indices address Shapes; instance positions are local to the chunk.
/// </summary>
internal sealed class RayVoxelChunkData
{
    public static RayVoxelChunkData Empty { get; } =
        new(Array.Empty<RayVoxelShape>(), Array.Empty<RayVoxelInstance>());

    public RayVoxelShape[] Shapes { get; }
    public RayVoxelInstance[] Instances { get; }
    public bool IsEmpty => Instances.Length == 0;
    public long UploadBytes => checked((long)Instances.Length * 15L +
        Shapes.Sum(static shape => shape.UploadBytes));

    public RayVoxelChunkData(RayVoxelShape[] shapes, RayVoxelInstance[] instances)
    {
        Shapes = shapes ?? throw new ArgumentNullException(nameof(shapes));
        Instances = instances ?? throw new ArgumentNullException(nameof(instances));
        if (shapes.Length > ushort.MaxValue + 1)
            throw new ArgumentOutOfRangeException(nameof(shapes), "A chunk cannot reference more than 65,536 unique ray voxel shapes.");

        foreach (RayVoxelInstance instance in instances)
            if (instance.ShapeIndex >= shapes.Length)
                throw new ArgumentException("An instance references a shape index that is not present in the shape table.", nameof(instances));
    }
}

/// <summary>
/// Reusable builder for render-chunk snapshots. Repeated placements of the same
/// shape share one fine texture and its two derived occupancy summaries.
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
        byte sunlightPositiveZ = 255, byte sunlightNegativeZ = 255)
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
            _shapes.Add(new RayVoxelShape(occupancy, materials, materialIds));
        }

        _instances.Add(new RayVoxelInstance((byte)x, (byte)y, (byte)z,
            palette, shapeIndex, sunlight, blockLight, flags,
            sunlightTop, sunlightBottom, sunlightPositiveX, sunlightNegativeX,
            sunlightPositiveZ, sunlightNegativeZ));
    }

    public RayVoxelChunkData Build()
    {
        if (_instances.Count == 0) return RayVoxelChunkData.Empty;
        return new RayVoxelChunkData(_shapes.ToArray(), _instances.ToArray());
    }
}
