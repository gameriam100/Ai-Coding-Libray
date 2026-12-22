using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace VoxelForge.Native;

internal readonly record struct BakedQuad(byte Face, byte Plane, byte U, byte V, byte Width, byte Height, bool OnEdge, byte Material);

internal sealed class BakedBlockShape
{
    private const int Size = 16;
    private static readonly ConditionalWeakTable<bool[], ShapeCacheBucket> Cache = new();
    public static BakedBlockShape Cube { get; } = Bake(Enumerable.Repeat(true, Size * Size * Size).ToArray(), null, null);
    public BakedQuad[] Quads { get; }
    public bool IsFullCube { get; }
    public int DetailQuadCount { get; }
    public string[]? Materials { get; private init; }
    private readonly ushort[][] _edges;

    private BakedBlockShape(BakedQuad[] quads, ushort[][] edges, bool fullCube)
    {
        Quads = quads;
        _edges = edges;
        IsFullCube = fullCube;
        DetailQuadCount = quads.Count(quad => !quad.OnEdge);
    }

    public static BakedBlockShape For(bool[] shape, byte[]? voxelMaterials, string[]? materials)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ShapeCacheBucket bucket = Cache.GetValue(shape, static key => new ShapeCacheBucket(key));
        var key = new MaterialKey(voxelMaterials, materials, cloneInputs: false);
        lock (bucket.Sync)
        {
            if (!bucket.MatchesShape(shape))
                bucket.ResetShape(shape);
            if (bucket.Entries.TryGetValue(key, out BakedBlockShape? cached))
                return cached;
            // Render only a coarse 8x8x8 representation. Each coarse cell is
            // expanded back to a 2x2x2 region so the existing 16-unit mesher,
            // UVs, and chunk-boundary masks remain unchanged. Collision and the
            // saved source shape continue to use the original 16x16x16 data.
            CoarsenForRendering(shape, voxelMaterials, materials,
                out bool[] renderShape, out byte[]? renderMaterials);
            BakedBlockShape baked = Bake(renderShape, renderMaterials, materials);
            bucket.Entries.Add(key.Snapshot(), baked);
            return baked;
        }
    }

    public int EdgeRow(int face, int row) => _edges[face][row];

    private sealed class ShapeCacheBucket
    {
        private bool[] _shapeSnapshot;
        public object Sync { get; } = new();
        public Dictionary<MaterialKey, BakedBlockShape> Entries { get; } = new();

        public ShapeCacheBucket(bool[] shape) => _shapeSnapshot = (bool[])shape.Clone();
        public bool MatchesShape(bool[] shape) => _shapeSnapshot.AsSpan().SequenceEqual(shape);

        public void ResetShape(bool[] shape)
        {
            Entries.Clear();
            _shapeSnapshot = (bool[])shape.Clone();
        }
    }

    private readonly struct MaterialKey : IEquatable<MaterialKey>
    {
        private readonly byte[]? _voxelMaterials;
        private readonly string[] _materials;

        public MaterialKey(byte[]? voxelMaterials, string[]? materials, bool cloneInputs)
        {
            bool colored = voxelMaterials is { Length: Size * Size * Size } && materials is { Length: > 0 };
            _voxelMaterials = colored
                ? cloneInputs ? (byte[])voxelMaterials!.Clone() : voxelMaterials
                : null;
            _materials = colored
                ? cloneInputs ? (string[])materials!.Clone() : materials!
                : Array.Empty<string>();
        }

        public MaterialKey Snapshot() => new(_voxelMaterials, _materials, cloneInputs: true);

        public bool Equals(MaterialKey other) =>
            ((_voxelMaterials is null && other._voxelMaterials is null) ||
             (_voxelMaterials is not null && other._voxelMaterials is not null &&
              _voxelMaterials.AsSpan().SequenceEqual(other._voxelMaterials))) &&
            _materials.SequenceEqual(other._materials, StringComparer.Ordinal);

        public override bool Equals(object? obj) => obj is MaterialKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            if (_voxelMaterials is not null)
                foreach (byte material in _voxelMaterials) hash.Add(material);
            foreach (string material in _materials)
                hash.Add(material, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }

    private static void CoarsenForRendering(bool[] source, byte[]? sourceMaterials,
        string[]? materials, out bool[] coarseShape, out byte[]? coarseMaterials)
    {
        coarseShape = new bool[Size * Size * Size];
        bool colored = sourceMaterials is { Length: Size * Size * Size } && materials is { Length: > 0 };
        coarseMaterials = colored ? new byte[Size * Size * Size] : null;
        Span<int> counts = stackalloc int[256];

        for (int y = 0; y < Size; y += 2)
        for (int z = 0; z < Size; z += 2)
        for (int x = 0; x < Size; x += 2)
        {
            counts.Clear();
            int filled = 0;
            bool mixedMaterials = false;
            int firstMaterial = -1;
            for (int dy = 0; dy < 2; dy++)
            for (int dz = 0; dz < 2; dz++)
            for (int dx = 0; dx < 2; dx++)
            {
                int index = (x + dx) + Size * ((z + dz) + Size * (y + dy));
                if (!source[index]) continue;
                filled++;
                if (!colored) continue;
                int sourceMaterial = sourceMaterials![index];
                counts[sourceMaterial]++;
                if (firstMaterial < 0) firstMaterial = sourceMaterial;
                else if (firstMaterial != sourceMaterial) mixedMaterials = true;
            }

            if (filled == 0) continue;

            // Keep isolated voxels and mixed-color groups at source resolution.
            // Majority-color replacement erased small details and color boundaries
            // in the 3D block renderer. Uniform groups can still use the cheaper
            // 8x8x8 representation.
            if (filled == 1 || mixedMaterials)
            {
                for (int dy = 0; dy < 2; dy++)
                for (int dz = 0; dz < 2; dz++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int index = (x + dx) + Size * ((z + dz) + Size * (y + dy));
                    if (!source[index]) continue;
                    coarseShape[index] = true;
                    if (colored) coarseMaterials![index] = sourceMaterials![index];
                }
                continue;
            }

            byte material = colored ? (byte)firstMaterial : (byte)0;
            for (int dy = 0; dy < 2; dy++)
            for (int dz = 0; dz < 2; dz++)
            for (int dx = 0; dx < 2; dx++)
            {
                int index = (x + dx) + Size * ((z + dz) + Size * (y + dy));
                coarseShape[index] = true;
                if (colored) coarseMaterials![index] = material;
            }
        }
    }

    private static BakedBlockShape Bake(bool[] shape, byte[]? voxelMaterials, string[]? materials)
    {
        bool colored = voxelMaterials is { Length: Size * Size * Size } && materials is { Length: > 0 };
        int materialCount = colored ? materials!.Length : 1;
        bool Filled(int x, int y, int z) =>
            (uint)x < Size && (uint)y < Size && (uint)z < Size && shape[x + Size * (z + Size * y)];

        var quads = new List<BakedQuad>();
        var edges = new ushort[6][];
        var rows = new ushort[Size];
        for (int face = 0; face < 6; face++)
        {
            edges[face] = new ushort[Size];
            bool positive = face is 0 or 2 or 4;
            int edgeSlice = positive ? Size - 1 : 0;
            for (int slice = 0; slice < Size; slice++)
            for (int material = 0; material < materialCount; material++)
            {
                Array.Clear(rows);
                for (int v = 0; v < Size; v++)
                for (int u = 0; u < Size; u++)
                {
                    (int x, int y, int z) = face switch
                    {
                        0 or 1 => (u, slice, v),
                        2 or 3 => (slice, v, u),
                        _ => (u, v, slice)
                    };
                    if (!Filled(x, y, z)) continue;
                    if (colored && voxelMaterials![x + Size * (z + Size * y)] != material) continue;
                    if (slice == edgeSlice) edges[face][v] |= (ushort)(1 << u);
                    int step = positive ? 1 : -1;
                    bool hidden = face switch
                    {
                        0 or 1 => Filled(x, y + step, z),
                        2 or 3 => Filled(x + step, y, z),
                        _ => Filled(x, y, z + step)
                    };
                    if (!hidden) rows[v] |= (ushort)(1 << u);
                }
                for (int v = 0; v < Size; v++)
                for (int u = 0; u < Size; u++)
                {
                    if ((rows[v] & (1 << u)) == 0) continue;
                    int width = 1;
                    while (u + width < Size && (rows[v] & (1 << (u + width))) != 0) width++;
                    int mask = ((1 << width) - 1) << u;
                    int height = 1;
                    while (v + height < Size && (rows[v + height] & mask) == mask) height++;
                    for (int row = v; row < v + height; row++) rows[row] = (ushort)(rows[row] & ~mask);
                    quads.Add(new BakedQuad((byte)face, (byte)(positive ? slice + 1 : slice),
                        (byte)u, (byte)v, (byte)width, (byte)height, slice == edgeSlice, colored ? (byte)material : byte.MaxValue));
                }
            }
        }
        bool oneColor = !colored || voxelMaterials!.Where((_, i) => shape[i]).Distinct().Count() <= 1;
        return new BakedBlockShape(quads.ToArray(), edges, oneColor && shape.All(filled => filled))
        {
            Materials = colored ? (string[])materials!.Clone() : null
        };
    }
}

/// <summary>
/// Snapshot-scoped lookup that avoids revalidating the same block definition's
/// 4,096 occupancy and material values for every placed instance in a chunk.
/// </summary>
internal sealed class BakedBlockShapeLookup
{
    private readonly Dictionary<string, BakedBlockShape> _shapes = new(StringComparer.Ordinal);

    public int Count => _shapes.Count;

    public BakedBlockShape GetOrBake(
        string blockId, bool[] shape, byte[]? voxelMaterials, string[]? materials)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blockId);
        if (_shapes.TryGetValue(blockId, out BakedBlockShape? baked))
            return baked;

        baked = BakedBlockShape.For(shape, voxelMaterials, materials);
        _shapes.Add(blockId, baked);
        return baked;
    }
}
