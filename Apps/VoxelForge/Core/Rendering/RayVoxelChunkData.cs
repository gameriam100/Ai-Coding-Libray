using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>
/// Compact CPU-side payload for the GPU voxel-ray renderer.
/// A shape is stored as one byte per voxel: zero is empty, one selects the
/// instance palette, and higher values select relative material layers. The layout matches the ray shader's X-fastest
/// 3D texture addressing: x + Size * (z + Size * y).
/// </summary>
internal sealed class RayVoxelShape
{
    public const int Size = 16;
    public const int VoxelCount = Size * Size * Size;

    private readonly byte[] _voxels;

    public ReadOnlyMemory<byte> Voxels => _voxels;
    public bool IsEmpty { get; }
    public int OccupiedVoxelCount { get; }
    public string[] MaterialIds { get; }

    public RayVoxelShape(ReadOnlySpan<bool> occupancy, ReadOnlySpan<byte> materials = default, string[]? materialIds = null)
    {
        if (occupancy.Length != VoxelCount)
            throw new ArgumentException($"Ray voxel shapes must contain exactly {VoxelCount} occupancy values.", nameof(occupancy));
        if (!materials.IsEmpty && materials.Length != VoxelCount)
            throw new ArgumentException($"Material data must contain exactly {VoxelCount} values.", nameof(materials));

        _voxels = new byte[VoxelCount];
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
    public long UploadBytes => checked((long)Instances.Length * 15L +
        (long)Shapes.Length * RayVoxelShape.VoxelCount);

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

            if ((instance.Flags & RayVoxelInstanceFlags.MicroVoxel) != 0)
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
