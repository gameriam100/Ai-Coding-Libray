using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace VoxelForge.Native;

internal readonly record struct BakedPlacement(int X, int Y, int Z, int LayerBase, BakedBlockShape Shape, int[]? Layers);

internal static class BakedChunkMesher
{
    private const int Cell = 16;
    private const int Plane = 256;
    internal static readonly (int U, int V)[][] Corners =
    [
        [(0, 0), (0, 1), (1, 1), (1, 0)], [(0, 1), (0, 0), (1, 0), (1, 1)],
        [(0, 0), (0, 1), (1, 1), (1, 0)], [(1, 0), (1, 1), (0, 1), (0, 0)],
        [(0, 0), (1, 0), (1, 1), (0, 1)], [(1, 0), (0, 0), (0, 1), (1, 1)]
    ];
    private readonly record struct Surface(int Layer, int Face, int Slice, int Sunlight);

    /// <summary>Shapes with at most this many baked quads are always meshed.</summary>
    public const int SimpleQuadLimit = 24;
    public const int MaxInteriorQuads = 16 * 1024;

    /// <summary>
    /// Quads the complex shapes of one chunk may add as a mesh. A few of them are cheaper
    /// meshed than ray traced; many cost about 88 bytes a quad and gain nothing, so the
    /// budget follows the tier's graphics memory.
    /// </summary>
    public static int ComplexQuadBudget(HardwareTier tier) => tier switch
    {
        HardwareTier.Low => 512,
        HardwareTier.Mid => 1024,
        _ => 1536
    };

    /// <summary>
    /// Separates placements into meshed and ray-traced ones. Complex shapes are meshed
    /// only when all of the chunk's together stay within <paramref name="complexQuadBudget"/>.
    /// Meshed interior faces are limited per chunk; past the limit the most complex shapes
    /// are ray traced.
    /// </summary>
    public static void Split(IReadOnlyList<BakedPlacement> placements,
        List<BakedPlacement> mesh, List<BakedPlacement> ray, int complexQuadBudget = 0)
    {
        long complex = 0;
        foreach (BakedPlacement placement in placements)
            if (placement.Shape.Quads.Length > SimpleQuadLimit) complex += placement.Shape.Quads.Length;
        bool meshComplex = complex <= complexQuadBudget;

        long interior = 0;
        foreach (BakedPlacement placement in placements)
        {
            if (placement.Shape.Quads.Length > SimpleQuadLimit && !meshComplex) ray.Add(placement);
            else
            {
                mesh.Add(placement);
                interior += placement.Shape.DetailQuadCount;
            }
        }
        if (interior <= MaxInteriorQuads) return;

        interior = 0;
        var simple = mesh.OrderBy(p => p.Shape.Quads.Length).ToArray();
        mesh.Clear();
        foreach (BakedPlacement placement in simple)
        {
            interior += placement.Shape.DetailQuadCount;
            (interior <= MaxInteriorQuads ? mesh : ray).Add(placement);
        }
    }

    public static void Build(IReadOnlyList<BakedPlacement> placements,
        Func<int, int, int, bool> isSolid, Func<int, int, int, BakedBlockShape?> shapeAt,
        Func<int, int, int, int, int> faceLight, bool cullHiddenFaces,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, CancellationToken token)
    {
        int start = output.Count;

        // Plane rows are temporary merge scratch. Rent once per build and reuse
        // for outer faces, fallback geometry, and interior faces instead of
        // allocating a fresh 8 KiB array for every pass and every chunk.
        PlaneRow[] dense = ArrayPool<PlaneRow>.Shared.Rent(Plane);
        try
        {
            void BuildOuterFaces(bool useCubeFallback)
            {
                Array.Clear(dense, 0, Plane);
                var surfaces = new Dictionary<Surface, Dictionary<int, PlaneRow>>();
                foreach (BakedPlacement placement in placements)
                {
                    token.ThrowIfCancellationRequested();
                    AddOuterFaces(placement, useCubeFallback ? BakedBlockShape.Cube : placement.Shape,
                        isSolid, shapeAt, faceLight, cullHiddenFaces, surfaces);
                }
                foreach (var pair in surfaces)
                {
                    token.ThrowIfCancellationRequested();
                    Merge(pair.Key, pair.Value, dense, regionOffsetX, regionOffsetY, regionOffsetZ, output, simpleLighting: true);
                }
            }

            BuildOuterFaces(useCubeFallback: false);
            if (output.Count / 4 > IndexedChunkMeshBuilder.MaxQuadsPerChunk)
            {
                output.RemoveRange(start, output.Count - start);
                BuildOuterFaces(useCubeFallback: true);
            }
            if (output.Count / 4 > IndexedChunkMeshBuilder.MaxQuadsPerChunk)
                throw new InvalidOperationException("Custom block outer geometry exceeds the chunk mesh limit.");

            // Interior microvoxel faces are accumulated chunk-wide so compatible
            // coplanar faces across adjacent placements can share one greedy quad.
            if (output.Count / 4 + MaxInteriorQuads > IndexedChunkMeshBuilder.MaxQuadsPerChunk) return;
            Array.Clear(dense, 0, Plane);
            var innerSurfaces = new Dictionary<Surface, Dictionary<int, PlaneRow>>();
            foreach (BakedPlacement placement in placements)
            {
                token.ThrowIfCancellationRequested();
                if (placement.Shape.DetailQuadCount == 0 ||
                    (cullHiddenFaces && IsBuried(placement, isSolid, shapeAt))) continue;
                AddInnerFaces(placement, innerSurfaces);
            }
            foreach (var pair in innerSurfaces)
            {
                token.ThrowIfCancellationRequested();
                Merge(pair.Key, pair.Value, dense, regionOffsetX, regionOffsetY, regionOffsetZ, output, inner: true);
            }
        }
        finally
        {
            ArrayPool<PlaneRow>.Shared.Return(dense, clearArray: true);
        }
    }

    private static void AddInnerFaces(in BakedPlacement block,
        Dictionary<Surface, Dictionary<int, PlaneRow>> surfaces)
    {
        foreach (BakedQuad quad in block.Shape.Quads)
        {
            if (quad.OnEdge) continue;
            (int axis, int cellU, int cellV) = quad.Face switch
            {
                0 or 1 => (block.Y, block.X, block.Z),
                2 or 3 => (block.X, block.Z, block.Y),
                _ => (block.Z, block.X, block.Y)
            };
            int layer = (block.Layers is not null && quad.Material < block.Layers.Length
                ? block.Layers[quad.Material] : block.LayerBase) +
                (quad.Face switch { 0 => 0, 1 => 1, _ => 2 });
            // Interior faces use full sunlight and neutral block light, as before.
            var key = new Surface(layer, quad.Face, axis * Cell + quad.Plane, 7);
            if (!surfaces.TryGetValue(key, out Dictionary<int, PlaneRow>? rows))
                surfaces.Add(key, rows = new Dictionary<int, PlaneRow>());
            int mask = ((1 << quad.Width) - 1) << quad.U;
            int offset = cellU * Cell;
            for (int row = quad.V; row < quad.V + quad.Height; row++)
            {
                int rowIndex = cellV * Cell + row;
                CollectionsMarshal.GetValueRefOrAddDefault(rows, rowIndex, out _).Add(offset, mask);
            }
        }
    }

    internal static bool IsBuried(in BakedPlacement block,
        Func<int, int, int, bool> isSolid, Func<int, int, int, BakedBlockShape?> shapeAt)
    {
        for (int face = 0; face < 6; face++)
        {
            int step = face % 2 == 0 ? 1 : -1;
            int x = block.X + (face is 2 or 3 ? step : 0);
            int y = block.Y + (face is 0 or 1 ? step : 0);
            int z = block.Z + (face is 4 or 5 ? step : 0);
            bool neighborOccupied = isSolid(x, y, z);
            BakedBlockShape? neighbor = shapeAt(x, y, z);
            if (!neighborOccupied && neighbor is null) return false;
            // A regular voxel covers the complete neighboring face. A custom
            // voxel only covers the microvoxels present on its touching edge.
            if (neighbor is null) continue;
            // A custom neighbor covers this side only when its complete
            // touching boundary is occupied, not merely when it has voxels
            // somewhere on that face.
            for (int row = 0; row < Cell; row++)
                if (neighbor.EdgeRow(face ^ 1, row) != ushort.MaxValue)
                    return false;
        }
        return true;
    }

    private static void AddOuterFaces(in BakedPlacement block, BakedBlockShape shape,
        Func<int, int, int, bool> isSolid, Func<int, int, int, BakedBlockShape?> shapeAt,
        Func<int, int, int, int, int> faceLight, bool cull,
        Dictionary<Surface, Dictionary<int, PlaneRow>> surfaces)
    {
        foreach (BakedQuad quad in shape.Quads)
        {
            if (!quad.OnEdge) continue;
            int face = quad.Face;
            BakedBlockShape? neighbor = null;
            if (cull)
            {
                int step = face % 2 == 0 ? 1 : -1;
                int x = block.X + (face is 2 or 3 ? step : 0);
                int y = block.Y + (face is 0 or 1 ? step : 0);
                int z = block.Z + (face is 4 or 5 ? step : 0);
                bool neighborOccupied = isSolid(x, y, z);
                neighbor = shapeAt(x, y, z);
                // Full cubes hide the complete face; custom blocks hide only
                // the portions their edge mask actually occupies.
                if (neighborOccupied && neighbor is null) continue;
            }
            (int axis, int cellU, int cellV) = face switch
            {
                0 or 1 => (block.Y, block.X, block.Z),
                2 or 3 => (block.X, block.Z, block.Y),
                _ => (block.Z, block.X, block.Y)
            };
            int layer = (block.Layers is not null && quad.Material < block.Layers.Length
                ? block.Layers[quad.Material] : block.LayerBase) + (face switch { 0 => 0, 1 => 1, _ => 2 });
            var key = new Surface(layer, face, axis * Cell + quad.Plane,
                faceLight(block.X, block.Y, block.Z, face));
            if (!surfaces.TryGetValue(key, out Dictionary<int, PlaneRow>? rows))
                surfaces.Add(key, rows = new Dictionary<int, PlaneRow>());
            int mask = ((1 << quad.Width) - 1) << quad.U;
            int offset = cellU * Cell;
            for (int row = quad.V; row < quad.V + quad.Height; row++)
            {
                int bits = neighbor is null ? mask : mask & ~neighbor.EdgeRow(face ^ 1, row);
                if (bits == 0) continue;
                int rowIndex = cellV * Cell + row;
                CollectionsMarshal.GetValueRefOrAddDefault(rows, rowIndex, out _).Add(offset, bits);
            }
        }
    }

    /// <summary>256 microvoxel columns of one plane row.</summary>
    [InlineArray(Words)]
    private struct PlaneRow
    {
        public const int Words = 4;
        private ulong _word;

        /// <summary>Sets up to 16 bits; runs from one block never cross a word.</summary>
        public void Add(int start, int bits) => this[start >> 6] |= (ulong)(uint)bits << (start & 63);
    }

    // Binary greedy merge: runs come from trailing-zero counts and whole rows
    // are tested and cleared a word at a time.
    private static void Merge(in Surface surface, Dictionary<int, PlaneRow> rows, PlaneRow[] dense,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ, List<PackedVoxelVertex> output,
        bool inner = false, bool simpleLighting = false)
    {
        PlaneRow used = default;
        foreach (var pair in rows)
        {
            dense[pair.Key] = pair.Value;
            used[pair.Key >> 6] |= 1UL << (pair.Key & 63);
        }

        // Every set bit is consumed, so the scratch rows end up cleared again.
        for (int usedWord = 0; usedWord < PlaneRow.Words; usedWord++)
        for (ulong pending = used[usedWord]; pending != 0; pending &= pending - 1)
        {
            int v = usedWord * 64 + BitOperations.TrailingZeroCount(pending);
            for (int word = 0; word < PlaneRow.Words; word++)
            {
                while (dense[v][word] != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(dense[v][word]);
                    int u = word * 64 + bit;
                    // Shifted-in zeros stop the count at the end of the word.
                    int width = BitOperations.TrailingZeroCount(~(dense[v][word] >> bit));
                    int lastWord = word;
                    if (bit + width == 64)
                        while (++lastWord < PlaneRow.Words)
                        {
                            int more = BitOperations.TrailingZeroCount(~dense[v][lastWord]);
                            width += more;
                            if (more < 64) break;
                        }
                    lastWord = (u + width - 1) >> 6;

                    PlaneRow mask = default;
                    for (int w = word; w <= lastWord; w++)
                    {
                        int low = Math.Max(u - w * 64, 0);
                        int count = Math.Min(u + width - w * 64, 64) - low;
                        mask[w] = (ulong.MaxValue >> (64 - count)) << low;
                        dense[v][w] &= ~mask[w];
                    }

                    int height = 1;
                    for (; v + height < Plane; height++)
                    {
                        int w = word;
                        while (w <= lastWord && (dense[v + height][w] & mask[w]) == mask[w]) w++;
                        if (w <= lastWord) break;
                        for (w = word; w <= lastWord; w++) dense[v + height][w] &= ~mask[w];
                    }

                    AddQuad(output, surface.Face, surface.Slice, u, v, width, height, surface.Layer,
                        surface.Sunlight / 7f, 0f, regionOffsetX, regionOffsetY, regionOffsetZ,
                        inner: inner, simpleLighting: simpleLighting);
                }
            }
        }
    }

    private static void AddQuad(List<PackedVoxelVertex> output, int face, int slice, int u, int v,
        int width, int height, int layer, float sunlight, float blockLight, int rox, int roy, int roz,
        bool inner = false, bool simpleLighting = false)
    {
        const float unit = 1f / Cell;
        float normal = face % 2 == 0 ? 1f : -1f;
        foreach ((int du, int dv) in Corners[face])
        {
            int cu = u + du * width, cv = v + dv * height;
            (int x, int y, int z) = face switch
            {
                0 or 1 => (cu, slice, cv), 2 or 3 => (slice, cv, cu), _ => (cu, cv, slice)
            };
            output.Add(PackedVoxelVertexBuilder.PackVertex(x * unit, y * unit, z * unit,
                face is 2 or 3 ? normal : 0, face is 0 or 1 ? normal : 0, face is 4 or 5 ? normal : 0,
                cu * unit, cv * unit, layer, 1f, sunlight, rox, roy, roz, blockLight, inner, simpleLighting));
        }
    }
}
