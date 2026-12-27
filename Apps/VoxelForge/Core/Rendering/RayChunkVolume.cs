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
        public bool Overlaps(Bounds other) => MinX < other.MaxX && other.MinX < MaxX &&
            MinY < other.MaxY && other.MinY < MaxY && MinZ < other.MaxZ && other.MinZ < MaxZ;
    }

    /// <summary>
    /// One box to rasterise. <paramref name="Room"/> is <see cref="Bounds.None"/>, or the
    /// sealed cavity (with its walls) the content is in: only a camera in there can see it.
    /// </summary>
    public readonly record struct Proxy(Bounds Box, Bounds Room)
    {
        public bool IsSealed => Room != Bounds.None;
    }

    /// <summary>Two boxes are joined when the joint box is at most this much larger.</summary>
    private const float MergeSlack = 1.2f;

    private RayChunkVolume(uint[] cells, ulong coarseMask, RayShapeData[] shapes, Bounds bounds, Proxy[] boxes)
    {
        Boxes = boxes;
        Cells = cells;
        CoarseMask = coarseMask;
        Shapes = shapes;
        TestsBounds = Array.Exists(shapes, static shape => shape.WorthBoundsTest);
        (MinX, MinY, MinZ, MaxX, MaxY, MaxZ) = bounds;
    }

    /// <summary>Treat as immutable.</summary>
    public uint[] Cells { get; }
    /// <summary>4^3 blocks of 4^3 cells (stop markers included): bit x + 4*(y + 4*z).</summary>
    public ulong CoarseMask { get; }
    /// <summary>Distinct shapes, indexed by (cell &amp; 0xFFFF) - 1.</summary>
    public RayShapeData[] Shapes { get; }
    /// <summary>
    /// Proxy boxes to rasterise: the tight bounds of each 4x4x4-cell group, neighbours
    /// joined where that adds little empty space. They never overlap; rays are clipped to
    /// the box they start from.
    /// </summary>
    public Proxy[] Boxes { get; }
    /// <summary>A shape wants its bounds tested on entry: drawn with that shader variant.</summary>
    public bool TestsBounds { get; }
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
        /// <param name="isOpaque">
        /// Cells that block sight completely, also asked one cell outside the chunk (-1..16).
        /// Content in a cavity with no way out is only drawn for a camera inside; cells with no
        /// open neighbour at all are not drawn. Null: everything counts as visible.
        /// </param>
        public RayChunkVolume? Build(Func<int, int, int, bool>? isOpaque = null)
        {
            ulong mask = 0;
            var used = new int[_shapes.Count]; // new index + 1; drops overwritten shapes
            var shapes = new List<RayShapeData>(_shapes.Count);
            var cells = (uint[])_cells.Clone();
            Rooms? rooms = null;
            // One entry per cavity and 4^3 group of cells: room 0 is the outside.
            var groups = new SortedDictionary<int, Bounds>();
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

                int room = 0;
                if (isOpaque is not null) room = (rooms ??= new Rooms(isOpaque)).Of(x, y, z);
                if (room < 0) continue;
                int key = room * 64 + (x >> 2) + 4 * ((y >> 2) + 4 * (z >> 2));
                var box = new Bounds(
                    x * 16 + shape.MinX, y * 16 + shape.MinY, z * 16 + shape.MinZ,
                    x * 16 + shape.MaxX, y * 16 + shape.MaxY, z * 16 + shape.MaxZ);
                groups[key] = groups.TryGetValue(key, out Bounds present) ? present.Include(box) : box;
            }

            if (shapes.Count == 0 || groups.Count == 0) return null;
            var boxes = new List<Proxy>(groups.Count);
            foreach (var (key, box) in groups)
                boxes.Add(new Proxy(box, key < 64 ? Bounds.None : rooms!.Box(key / 64)));
            Merge(boxes);
            Bounds total = boxes[0].Box;
            foreach (Proxy proxy in boxes) total = total.Include(proxy.Box);
            return new RayChunkVolume(cells, mask, shapes.ToArray(), total, boxes.ToArray());
        }

        private static void Merge(List<Proxy> boxes)
        {
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < boxes.Count; i++)
                for (int j = i + 1; j < boxes.Count; j++)
                {
                    Proxy a = boxes[i], b = boxes[j];
                    if (a.Room != b.Room) continue;
                    Bounds joint = a.Box.Include(b.Box);
                    if (joint.Volume > (a.Box.Volume + b.Box.Volume) * MergeSlack) continue;
                    bool clear = true;
                    for (int k = 0; k < boxes.Count && clear; k++)
                        clear = k == i || k == j || !joint.Overlaps(boxes[k].Box);
                    if (!clear) continue;
                    boxes[i] = new Proxy(joint, a.Room);
                    boxes.RemoveAt(j--);
                    merged = true;
                }
            }
        }

        /// <summary>Flood fill of the chunk plus one cell around it through non-opaque cells.</summary>
        private sealed class Rooms
        {
            private const int Edge = Size + 2;
            private static readonly int[] Neighbours = [1, -1, Edge, -Edge, Edge * Edge, -Edge * Edge];
            // 0 = opaque or not visited, 1 = connected to outside the chunk, 2.. = cavity.
            private readonly ushort[] _room = new ushort[Edge * Edge * Edge];
            private readonly bool[] _opaque = new bool[Edge * Edge * Edge];
            private readonly List<Bounds> _boxes = new();

            public Rooms(Func<int, int, int, bool> isOpaque)
            {
                for (int i = 0; i < _opaque.Length; i++)
                    _opaque[i] = isOpaque(i % Edge - 1, i / (Edge * Edge) - 1, i / Edge % Edge - 1);
                var queue = new Queue<int>();
                for (int i = 0; i < _opaque.Length; i++)
                    if (!_opaque[i] && !Inside(i)) { _room[i] = 1; queue.Enqueue(i); }
                Flood(queue, 1);
                ushort next = 2;
                for (int i = 0; i < _opaque.Length; i++)
                {
                    if (_opaque[i] || _room[i] != 0 || !Inside(i)) continue;
                    _room[i] = next;
                    queue.Enqueue(i);
                    Bounds cells = Flood(queue, next++);
                    // The cavity and its walls, in microvoxels.
                    _boxes.Add(new Bounds((cells.MinX - 1) * 16, (cells.MinY - 1) * 16, (cells.MinZ - 1) * 16,
                        (cells.MaxX + 1) * 16, (cells.MaxY + 1) * 16, (cells.MaxZ + 1) * 16));
                }
            }

            private static bool Inside(int i) => i % Edge is > 0 and <= Size &&
                i / Edge % Edge is > 0 and <= Size && i / (Edge * Edge) is > 0 and <= Size;

            // Marks everything reachable inside the chunk; returns the cell box, max exclusive.
            private Bounds Flood(Queue<int> queue, ushort room)
            {
                Bounds cells = Bounds.None;
                while (queue.TryDequeue(out int at))
                {
                    if (Inside(at))
                    {
                        int x = at % Edge - 1, y = at / (Edge * Edge) - 1, z = at / Edge % Edge - 1;
                        cells = cells.Include(new Bounds(x, y, z, x + 1, y + 1, z + 1));
                    }
                    foreach (int offset in Neighbours)
                    {
                        int to = at + offset;
                        if ((uint)to >= _room.Length || !Inside(to) || _opaque[to] || _room[to] != 0) continue;
                        _room[to] = room;
                        queue.Enqueue(to);
                    }
                }
                return cells;
            }

            /// <summary>0 = seen from outside, n = only from inside cavity n, -1 = never.</summary>
            public int Of(int x, int y, int z)
            {
                int at = x + 1 + Edge * (z + 1 + Edge * (y + 1));
                if (!_opaque[at]) return _room[at] - 1;
                // A full cube shape is seen from whatever is next to it.
                int seen = -1;
                foreach (int offset in Neighbours)
                {
                    int to = at + offset;
                    if (_opaque[to]) continue;
                    int room = _room[to] - 1;
                    if (room == 0 || (seen > 0 && room != seen)) return 0;
                    seen = room;
                }
                return seen;
            }

            public Bounds Box(int room) => _boxes[room - 1];
        }

        private static int CellIndex(int x, int y, int z)
        {
            if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size)
                throw new ArgumentOutOfRangeException(nameof(x), "Cell coordinates must be 0..15.");
            return x + Size * (y + Size * z);
        }
    }
}
