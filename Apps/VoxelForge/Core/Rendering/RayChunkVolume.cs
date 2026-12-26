using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>
/// Ray representation of one 16^3 render chunk. Cells are x + 16*(y + 16*z):
/// 0 = empty, else (local shape index + 1) | layerBase &lt;&lt; 16. A low half of
/// <see cref="StopMarker"/> is an opaque plain cube: the ray ends there (the raster mesh
/// draws it). Before upload the renderer replaces the local index with its GPU slot.
/// </summary>
internal sealed class RayChunkVolume
{
    public const int Size = 16;
    public const int CellCount = Size * Size * Size;
    public const uint StopMarker = 0xFFFF;

    private RayChunkVolume(uint[] cells, ulong coarseMask, RayShapeData[] shapes, Bounds bounds)
    {
        Cells = cells;
        CoarseMask = coarseMask;
        Shapes = shapes;
        (MinX, MinY, MinZ, MaxX, MaxY, MaxZ) = bounds;
    }

    /// <summary>Treat as immutable.</summary>
    public uint[] Cells { get; }
    /// <summary>4^3 blocks of 4^3 cells (stop markers included): bit x + 4*(y + 4*z).</summary>
    public ulong CoarseMask { get; }
    /// <summary>Distinct shapes, indexed by (cell &amp; 0xFFFF) - 1.</summary>
    public RayShapeData[] Shapes { get; }
    // Tight bounds of shape voxels in chunk microvoxels 0..256, max exclusive. Stops excluded.
    public int MinX { get; }
    public int MinY { get; }
    public int MinZ { get; }
    public int MaxX { get; }
    public int MaxY { get; }
    public int MaxZ { get; }

    private readonly record struct Bounds(int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ);

    public sealed class Builder
    {
        private readonly uint[] _cells = new uint[CellCount];
        private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
        private readonly List<RayShapeData> _shapes = new();

        public void SetShape(int x, int y, int z, RayShapeData shape, ushort layerBase)
        {
            ArgumentNullException.ThrowIfNull(shape);
            int cell = CellIndex(x, y, z);
            if (!_indices.TryGetValue(shape.ContentKey, out int index))
            {
                index = _shapes.Count;
                _shapes.Add(shape);
                _indices.Add(shape.ContentKey, index);
            }
            _cells[cell] = (uint)(index + 1) | (uint)layerBase << 16;
        }

        public void SetStop(int x, int y, int z) => _cells[CellIndex(x, y, z)] = StopMarker;

        /// <summary>Null when the chunk has no ray shapes (stop markers alone draw nothing).</summary>
        public RayChunkVolume? Build()
        {
            ulong mask = 0;
            int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = 0, maxY = 0, maxZ = 0;
            var used = new int[_shapes.Count]; // new index + 1; drops overwritten shapes
            var shapes = new List<RayShapeData>(_shapes.Count);
            var cells = (uint[])_cells.Clone();
            for (int i = 0; i < CellCount; i++)
            {
                uint value = cells[i];
                if (value == 0) continue;
                int x = i & 15, y = (i >> 4) & 15, z = i >> 8;
                mask |= 1UL << ((x >> 2) + 4 * ((y >> 2) + 4 * (z >> 2)));
                if ((value & 0xFFFF) == StopMarker) continue;

                int old = (int)(value & 0xFFFF) - 1;
                RayShapeData shape = _shapes[old];
                if (used[old] == 0)
                {
                    shapes.Add(shape);
                    used[old] = shapes.Count;
                }
                cells[i] = (value & 0xFFFF0000u) | (uint)used[old];
                minX = Math.Min(minX, x * 16 + shape.MinX); maxX = Math.Max(maxX, x * 16 + shape.MaxX);
                minY = Math.Min(minY, y * 16 + shape.MinY); maxY = Math.Max(maxY, y * 16 + shape.MaxY);
                minZ = Math.Min(minZ, z * 16 + shape.MinZ); maxZ = Math.Max(maxZ, z * 16 + shape.MaxZ);
            }

            if (shapes.Count == 0) return null;
            return new RayChunkVolume(cells, mask, shapes.ToArray(), new Bounds(minX, minY, minZ, maxX, maxY, maxZ));
        }

        private static int CellIndex(int x, int y, int z)
        {
            if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size)
                throw new ArgumentOutOfRangeException(nameof(x), "Cell coordinates must be 0..15.");
            return x + Size * (y + Size * z);
        }
    }
}
