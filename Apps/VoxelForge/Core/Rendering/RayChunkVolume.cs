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
    /// <summary>Bit 31 of a cell: microvoxels, not a 3D block. The layer base keeps bits 16..30.</summary>
    public const uint MicroFlag = 0x80000000u;

    /// <summary>Tight box in chunk microvoxels, max exclusive.</summary>
    public readonly record struct Bounds(int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ)
    {
        public static readonly Bounds None = new(256, 256, 256, 0, 0, 0);
        public long Volume => (long)(MaxX - MinX) * (MaxY - MinY) * (MaxZ - MinZ);
        public Bounds Include(Bounds other) => new(
            Math.Min(MinX, other.MinX), Math.Min(MinY, other.MinY), Math.Min(MinZ, other.MinZ),
            Math.Max(MaxX, other.MaxX), Math.Max(MaxY, other.MaxY), Math.Max(MaxZ, other.MaxZ));
    }

    private RayChunkVolume(uint[] cells, ulong coarseMask, RayShapeData[] shapes, Bounds bounds, Bounds[] boxes)
    {
        Boxes = boxes;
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
    /// <summary>
    /// Proxy boxes to rasterise: the whole bounds, or one per occupied octant when that
    /// covers much less empty space. Rays are clipped to the box they start from.
    /// </summary>
    public Bounds[] Boxes { get; }
    // Tight bounds of shape voxels in chunk microvoxels 0..256, max exclusive. Stops excluded.
    public int MinX { get; }
    public int MinY { get; }
    public int MinZ { get; }
    public int MaxX { get; }
    public int MaxY { get; }
    public int MaxZ { get; }

    public sealed class Builder
    {
        private readonly uint[] _cells = new uint[CellCount];
        private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
        private readonly List<RayShapeData> _shapes = new();

        public void SetShape(int x, int y, int z, RayShapeData shape, ushort layerBase, bool micro = false)
        {
            ArgumentNullException.ThrowIfNull(shape);
            int cell = CellIndex(x, y, z);
            if (!_indices.TryGetValue(shape.ContentKey, out int index))
            {
                index = _shapes.Count;
                _shapes.Add(shape);
                _indices.Add(shape.ContentKey, index);
            }
            _cells[cell] = (uint)(index + 1) | (uint)layerBase << 16 | (micro ? MicroFlag : 0u);
        }

        public void SetStop(int x, int y, int z) => _cells[CellIndex(x, y, z)] = StopMarker;

        /// <summary>Null when the chunk has no ray shapes (stop markers alone draw nothing).</summary>
        public RayChunkVolume? Build()
        {
            ulong mask = 0;
            var octants = new Bounds[8];
            Array.Fill(octants, Bounds.None);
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
                int octant = (x >> 3) + 2 * (y >> 3) + 4 * (z >> 3);
                octants[octant] = octants[octant].Include(new Bounds(
                    x * 16 + shape.MinX, y * 16 + shape.MinY, z * 16 + shape.MinZ,
                    x * 16 + shape.MaxX, y * 16 + shape.MaxY, z * 16 + shape.MaxZ));
            }

            if (shapes.Count == 0) return null;
            Bounds[] boxes = Array.FindAll(octants, box => box != Bounds.None);
            Bounds total = boxes[0];
            long parts = 0;
            foreach (Bounds box in boxes)
            {
                total = total.Include(box);
                parts += box.Volume;
            }
            if (parts * 2 > total.Volume) boxes = [total];
            return new RayChunkVolume(cells, mask, shapes.ToArray(), total, boxes);
        }

        private static int CellIndex(int x, int y, int z)
        {
            if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size)
                throw new ArgumentOutOfRangeException(nameof(x), "Cell coordinates must be 0..15.");
            return x + Size * (y + Size * z);
        }
    }
}
