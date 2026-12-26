using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace VoxelForge.Native;

/// <summary>
/// GPU-ready form of one 16^3 ray shape. Bits are 4x4x2 RGBA32UI texels (512 bytes):
/// texel (x>>2, y>>2, z>>3), channel x&amp;3, bit (y&amp;3) + (z&amp;7)*4, texel X fastest.
/// Factory inputs use the engine voxel layout x + 16*(z + 16*y) (BakedBlockShape,
/// micro pages); <see cref="Materials"/> uses x + 16*(y + 16*z) for direct 3D upload.
/// </summary>
internal sealed class RayShapeData
{
    public const int Size = 16;
    public const int VoxelCount = Size * Size * Size;
    public const int WordCount = 128;

    private readonly uint[] _bits;
    private readonly ushort[]? _materials;

    private RayShapeData(uint[] bits, ushort[]? materials)
    {
        _bits = bits;
        _materials = materials;
        int minX = Size, minY = Size, minZ = Size, maxX = 0, maxY = 0, maxZ = 0;
        for (int word = 0; word < WordCount; word++)
        {
            uint value = bits[word];
            if (value == 0) continue;
            int texel = word >> 2;
            int x = (texel & 3) * 4 + (word & 3);
            while (value != 0)
            {
                int bit = BitOperations.TrailingZeroCount(value);
                value &= value - 1;
                int y = ((texel >> 2) & 3) * 4 + (bit & 3);
                int z = (texel >> 4) * 8 + (bit >> 2);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x + 1);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y + 1);
                minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z + 1);
                CoarseMask |= 1UL << ((x >> 2) + 4 * ((y >> 2) + 4 * (z >> 2)));
                OccupiedCount++;
            }
        }
        (MinX, MinY, MinZ, MaxX, MaxY, MaxZ) = (minX, minY, minZ, maxX, maxY, maxZ);

        ReadOnlySpan<byte> bitBytes = MemoryMarshal.AsBytes(bits.AsSpan());
        if (materials is null)
            ContentKey = Convert.ToHexString(SHA256.HashData(bitBytes));
        else
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(bitBytes);
            hash.AppendData(MemoryMarshal.AsBytes(materials.AsSpan()));
            ContentKey = Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    /// <summary>128 words, four per texel; upload as one 4x4x2 RGBA32UI box.</summary>
    public ReadOnlySpan<uint> Bits => _bits;
    /// <summary>Absolute atlas layer base + 1 per occupied voxel (0 = empty); null for one material.</summary>
    public ReadOnlySpan<ushort> Materials => _materials;
    public bool HasMaterials => _materials is not null;
    /// <summary>4^3 cells of 4^3 voxels: bit cx + 4*(cy + 4*cz).</summary>
    public ulong CoarseMask { get; }
    public int MinX { get; }
    public int MinY { get; }
    public int MinZ { get; }
    public int MaxX { get; }
    public int MaxY { get; }
    public int MaxZ { get; }
    /// <summary>
    /// minX | minY&lt;&lt;5 | minZ&lt;&lt;10 | maxX&lt;&lt;15 | maxY&lt;&lt;20 | maxZ&lt;&lt;25 (max exclusive),
    /// plus <see cref="SolidBoxBit"/> and <see cref="TestBoundsBit"/>.
    /// </summary>
    public uint PackedBounds => (uint)(MinX | MinY << 5 | MinZ << 10 | MaxX << 15 | MaxY << 20 | MaxZ << 25) |
        (IsSolidBox ? SolidBoxBit : 0u) | (WorthBoundsTest ? TestBoundsBit : 0u);
    public const uint SolidBoxBit = 1u << 30;
    public const uint TestBoundsBit = 1u << 31;
    /// <summary>The bounds are completely filled (cube, slab, pillar): entering them is the hit.</summary>
    public bool IsSolidBox => OccupiedCount == BoundsVolume;
    /// <summary>
    /// Whether a ray entering the cell tests the bounds first. The test costs more than it
    /// saves when the bounds are most of the cell; a box smaller than the cell but filled
    /// needs it for the hit, a full cube needs none.
    /// </summary>
    public bool WorthBoundsTest => BoundsVolume <= VoxelCount / 2 || (IsSolidBox && BoundsVolume < VoxelCount);
    private int BoundsVolume => (MaxX - MinX) * (MaxY - MinY) * (MaxZ - MinZ);
    public int OccupiedCount { get; private set; }
    public string ContentKey { get; }

    public bool IsOccupied(int x, int y, int z)
    {
        if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size) return false;
        return (_bits[WordIndex(x, y, z)] >> ((y & 3) + (z & 7) * 4) & 1u) != 0;
    }

    public static int WordIndex(int x, int y, int z) => ((x >> 2) + 4 * ((y >> 2) + 4 * (z >> 3))) * 4 + (x & 3);

    /// <summary>Single-material shape; the material lives in the chunk cell. Null when empty.</summary>
    public static RayShapeData? FromOccupancy(ReadOnlySpan<bool> occupancy)
    {
        if (occupancy.Length != VoxelCount)
            throw new ArgumentException($"A shape needs {VoxelCount} occupancy values.", nameof(occupancy));
        var bits = new uint[WordCount];
        bool any = false;
        for (int i = 0; i < VoxelCount; i++)
        {
            if (!occupancy[i]) continue;
            Set(bits, i & 15, i >> 8, (i >> 4) & 15);
            any = true;
        }
        return any ? new RayShapeData(bits, null) : null;
    }

    /// <summary>
    /// Builds from absolute layer base + 1 per voxel (0 = empty). When only one material
    /// occurs, no material array is kept and <paramref name="uniformLayerBase"/> receives
    /// the layer base for the chunk cell; otherwise it is 0. Null when empty.
    /// </summary>
    public static RayShapeData? FromLayers(ReadOnlySpan<ushort> layersPlusOne, out ushort uniformLayerBase)
    {
        if (layersPlusOne.Length != VoxelCount)
            throw new ArgumentException($"A shape needs {VoxelCount} layer values.", nameof(layersPlusOne));
        uniformLayerBase = 0;
        var bits = new uint[WordCount];
        ushort first = 0;
        bool mixed = false;
        for (int i = 0; i < VoxelCount; i++)
        {
            ushort layer = layersPlusOne[i];
            if (layer == 0) continue;
            if (first == 0) first = layer;
            else mixed |= layer != first;
            Set(bits, i & 15, i >> 8, (i >> 4) & 15);
        }
        if (first == 0) return null;
        if (!mixed)
        {
            uniformLayerBase = (ushort)(first - 1);
            return new RayShapeData(bits, null);
        }

        var materials = new ushort[VoxelCount];
        for (int i = 0; i < VoxelCount; i++)
        {
            int x = i & 15, z = (i >> 4) & 15, y = i >> 8;
            materials[x + Size * (y + Size * z)] = layersPlusOne[i];
        }
        return new RayShapeData(bits, materials);
    }

    private static void Set(uint[] bits, int x, int y, int z) =>
        bits[WordIndex(x, y, z)] |= 1u << ((y & 3) + (z & 7) * 4);
}
