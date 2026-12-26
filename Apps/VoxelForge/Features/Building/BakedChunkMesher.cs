using System;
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

    public static int Build(IReadOnlyList<BakedPlacement> placements,
        Func<int, int, int, bool> isSolid, Func<int, int, int, BakedBlockShape?> shapeAt,
        Func<int, int, int, int, int> faceLight, bool cullHiddenFaces,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, List<PackedVoxelVertex> detailOutput, CancellationToken token,
        List<DetailBatch>? batches = null)
    {
        long detail = 0;
        foreach (BakedPlacement placement in placements)
            detail += placement.Shape.DetailQuadCount;
        int start = output.Count;

        void BuildOuterFaces(bool useCubeFallback)
        {
            var surfaces = new Dictionary<Surface, Dictionary<int, PlaneRow>>();
            foreach (BakedPlacement placement in placements)
            {
                token.ThrowIfCancellationRequested();
                AddOuterFaces(placement, useCubeFallback ? BakedBlockShape.Cube : placement.Shape,
                    isSolid, shapeAt, faceLight, cullHiddenFaces, surfaces);
            }
            var dense = new PlaneRow[Plane];
            foreach (var pair in surfaces)
            {
                token.ThrowIfCancellationRequested();
                Merge(pair.Key, pair.Value, dense, regionOffsetX, regionOffsetY, regionOffsetZ, output);
            }
        }

        bool usedCubeFallback = false;
        BuildOuterFaces(useCubeFallback: false);
        if (output.Count / 4 > IndexedChunkMeshBuilder.MaxQuadsPerChunk)
        {
            output.RemoveRange(start, output.Count - start);
            BuildOuterFaces(useCubeFallback: true);
            usedCubeFallback = true;
        }
        if (output.Count / 4 > IndexedChunkMeshBuilder.MaxQuadsPerChunk)
            throw new InvalidOperationException("Custom block outer geometry exceeds the chunk mesh limit.");

        // Outer faces stay in the always-visible base range. Interior microvoxel
        // faces are staged separately so the caller can append them after other
        // chunk detail and enforce the shared index-buffer limit once.
        int baseQuadCount = output.Count / 4;
        if (usedCubeFallback || detail == 0)
            return baseQuadCount;

        if (batches is not null)
        {
            var grouped = new Dictionary<PackedVoxelVertex[], List<float>>();
            foreach (BakedPlacement placement in placements)
            {
                token.ThrowIfCancellationRequested();
                if (placement.Shape.DetailQuadCount == 0 ||
                    (cullHiddenFaces && IsBuried(placement, isSolid, shapeAt))) continue;
                PackedVoxelVertex[] mesh = DetailVertices(placement.Shape, placement.Layers);
                if (!grouped.TryGetValue(mesh, out List<float>? data))
                    grouped.Add(mesh, data = new List<float>());
                data.Add(regionOffsetX + placement.X);
                data.Add(regionOffsetY + placement.Y);
                data.Add(regionOffsetZ + placement.Z);
                // Coloured shapes already carry their layers in the mesh.
                data.Add(placement.Layers is null ? placement.LayerBase : 0);
            }
            foreach (var pair in grouped)
                batches.Add(new DetailBatch(pair.Key, pair.Value.ToArray()));
            return baseQuadCount;
        }

        // Each block gets its detail while room remains. Blocks touching open air
        // go first, so a large fill never strips detail from every block at once.
        long budget = IndexedChunkMeshBuilder.MaxQuadsPerChunk - baseQuadCount - detailOutput.Count / 4;
        foreach (BakedPlacement placement in (IEnumerable<BakedPlacement>)(detail <= budget
            ? placements
            : placements.OrderByDescending(p => TouchesAir(p, isSolid, shapeAt))))
        {
            token.ThrowIfCancellationRequested();
            if (placement.Shape.DetailQuadCount == 0 || placement.Shape.DetailQuadCount > budget ||
                (cullHiddenFaces && IsBuried(placement, isSolid, shapeAt))) continue;
            budget -= placement.Shape.DetailQuadCount;

            foreach (BakedQuad quad in placement.Shape.Quads)
            {
                if (quad.OnEdge) continue;
                int layer = (placement.Layers is not null && quad.Material < placement.Layers.Length
                    ? placement.Layers[quad.Material] : placement.LayerBase) +
                    (quad.Face switch { 0 => 0, 1 => 1, _ => 2 });
                AddQuad(detailOutput, quad.Face, quad.Plane, quad.U, quad.V, quad.Width, quad.Height,
                    layer, 1f, 0f,
                    regionOffsetX + placement.X, regionOffsetY + placement.Y, regionOffsetZ + placement.Z);
            }
        }

        return baseQuadCount;
    }

    private static bool TouchesAir(in BakedPlacement block,
        Func<int, int, int, bool> isSolid, Func<int, int, int, BakedBlockShape?> shapeAt)
    {
        for (int face = 0; face < 6; face++)
        {
            int step = face % 2 == 0 ? 1 : -1;
            int x = block.X + (face is 2 or 3 ? step : 0);
            int y = block.Y + (face is 0 or 1 ? step : 0);
            int z = block.Z + (face is 4 or 5 ? step : 0);
            if (!isSolid(x, y, z) && shapeAt(x, y, z) is null) return true;
        }
        return false;
    }

    private static bool IsBuried(in BakedPlacement block,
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
        int regionOffsetX, int regionOffsetY, int regionOffsetZ, List<PackedVoxelVertex> output)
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
                        surface.Sunlight / 7f, 0f, regionOffsetX, regionOffsetY, regionOffsetZ);
                }
            }
        }
    }

    private static PackedVoxelVertex[] DetailVertices(BakedBlockShape shape, int[]? layers) =>
        VoxelShapeGeometryCache.Shared.GetOrAdd(shape, layers, () => CreateDetail(shape, layers));

    private static PackedVoxelVertex[] CreateDetail(BakedBlockShape shape, int[]? layers)
    {
        var vertices = new List<PackedVoxelVertex>(shape.DetailQuadCount * 4);
        // Largest first: distant blocks draw only the start of this mesh.
        foreach (BakedQuad quad in shape.Quads.OrderByDescending(q => q.Width * q.Height))
            if (!quad.OnEdge)
                AddQuad(vertices, quad.Face, quad.Plane, quad.U, quad.V, quad.Width, quad.Height,
                    (layers is null ? 0 : layers[quad.Material]) + (quad.Face switch { 0 => 0, 1 => 1, _ => 2 }), 1f, 0f, 0, 0, 0);
        return vertices.ToArray();
    }

    private static void AddQuad(List<PackedVoxelVertex> output, int face, int slice, int u, int v,
        int width, int height, int layer, float sunlight, float blockLight, int rox, int roy, int roz)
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
                cu * unit, cv * unit, layer, 1f, sunlight, rox, roy, roz, blockLight));
        }
    }
}
