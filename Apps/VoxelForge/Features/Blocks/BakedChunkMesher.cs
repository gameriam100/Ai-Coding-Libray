using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace VoxelForge.Native;

internal readonly record struct BakedPlacement(int X, int Y, int Z, int LayerBase, byte BlockLight, BakedBlockShape Shape, int[]? Layers);

internal static class BakedChunkMesher
{
    private const int Cell = 16;
    private const int Plane = 256;
    private const int Words = Plane / 64;
    private const int DetailQuadBudget = 60_000;
    private static readonly (int U, int V)[][] Corners =
    [
        [(0, 0), (0, 1), (1, 1), (1, 0)], [(0, 1), (0, 0), (1, 0), (1, 1)],
        [(0, 0), (0, 1), (1, 1), (1, 0)], [(1, 0), (1, 1), (0, 1), (0, 0)],
        [(0, 0), (1, 0), (1, 1), (0, 1)], [(1, 0), (0, 0), (0, 1), (1, 1)]
    ];
    private readonly record struct Surface(int Layer, int Face, int Slice, int Sunlight, byte BlockLight);

    public static BlockInstanceBatch[] Build(IReadOnlyList<BakedPlacement> placements,
        Func<int, int, int, bool> isSolid, Func<int, int, int, BakedBlockShape?> shapeAt,
        Func<int, int, int, int, int> faceLight, bool cullHiddenFaces,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, CancellationToken token)
    {
        long detail = 0;
        foreach (BakedPlacement placement in placements) detail += placement.Shape.DetailQuadCount;
        bool asCubes = detail > DetailQuadBudget;
        int start = output.Count;
        while (true)
        {
            var surfaces = new Dictionary<Surface, ulong[]>();
            foreach (BakedPlacement placement in placements)
            {
                token.ThrowIfCancellationRequested();
                AddOuterFaces(placement, asCubes ? BakedBlockShape.Cube : placement.Shape,
                    isSolid, shapeAt, faceLight, cullHiddenFaces, surfaces);
            }
            foreach (var pair in surfaces)
            {
                token.ThrowIfCancellationRequested();
                Merge(pair.Key, pair.Value, regionOffsetX, regionOffsetY, regionOffsetZ, output);
            }
            if (asCubes || output.Count / 4 <= IndexedChunkMeshBuilder.MaxQuadsPerChunk) break;
            output.RemoveRange(start, output.Count - start);
            asCubes = true;
        }
        if (asCubes) return [];

        var groups = new Dictionary<(BakedBlockShape Shape, int[]? Layers), List<BlockInstanceData>>();
        foreach (BakedPlacement placement in placements)
        {
            if (placement.Shape.DetailQuadCount == 0) continue;
            if (cullHiddenFaces && IsBuried(placement, isSolid, shapeAt)) continue;
            int brightest = 0;
            for (int face = 0; face < 6; face++)
                brightest = Math.Max(brightest, faceLight(placement.X, placement.Y, placement.Z, face));
            // Layer mappings are part of the rendered geometry. Grouping only by
            // shape caused blocks with different tiny-block colors to reuse the
            // first block's material layers.
            var key = (placement.Shape, placement.Layers);
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = new List<BlockInstanceData>();
            list.Add(new BlockInstanceData
            {
                X = (byte)(regionOffsetX + placement.X), Y = (byte)(regionOffsetY + placement.Y),
                Z = (byte)(regionOffsetZ + placement.Z), Layer = (ushort)(placement.Layers is null ? placement.LayerBase : 0),
                Darkness = (byte)Math.Round((7 - brightest) * 255 / 7.0), BlockLight = placement.BlockLight
            });
        }
        var batches = new List<BlockInstanceBatch>(groups.Count);
        foreach (var group in groups)
            batches.Add(new BlockInstanceBatch(DetailVertices(group.Key.Shape, group.Key.Layers),
                group.Value.ToArray()));
        return batches.ToArray();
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
            if (isSolid(x, y, z)) continue;

            BakedBlockShape? neighbor = shapeAt(x, y, z);
            if (neighbor is null || !HasFullyFilledFace(neighbor, face ^ 1))
                return false;
        }
        return true;
    }

    private static bool HasFullyFilledFace(BakedBlockShape shape, int face)
    {
        if (shape.IsFullCube) return true;
        for (int row = 0; row < Cell; row++)
            if (shape.EdgeRow(face, row) != ushort.MaxValue)
                return false;
        return true;
    }

    private static void AddOuterFaces(in BakedPlacement block, BakedBlockShape shape,
        Func<int, int, int, bool> isSolid, Func<int, int, int, BakedBlockShape?> shapeAt,
        Func<int, int, int, int, int> faceLight, bool cull, Dictionary<Surface, ulong[]> surfaces)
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
                if (isSolid(x, y, z)) continue;
                neighbor = shapeAt(x, y, z);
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
                faceLight(block.X, block.Y, block.Z, face), block.BlockLight);
            ulong[]? rows = null;
            int mask = ((1 << quad.Width) - 1) << quad.U;
            int offset = cellU * Cell;
            for (int row = quad.V; row < quad.V + quad.Height; row++)
            {
                int bits = neighbor is null ? mask : mask & ~neighbor.EdgeRow(face ^ 1, row);
                if (bits == 0) continue;
                if (rows is null && !surfaces.TryGetValue(key, out rows))
                    surfaces[key] = rows = new ulong[Plane * Words];
                int rowOffset = (cellV * Cell + row) * Words;
                int word = offset >> 6;
                int shift = offset & 63;
                rows[rowOffset + word] |= (ulong)bits << shift;
                if (shift > 48 && word + 1 < Words)
                    rows[rowOffset + word + 1] |= (ulong)bits >> (64 - shift);
            }
        }
    }

    private static void Merge(in Surface surface, ulong[] rows, int regionOffsetX, int regionOffsetY,
        int regionOffsetZ, List<PackedVoxelVertex> output)
    {
        bool Has(int u, int v) => (rows[v * Words + (u >> 6)] & (1UL << (u & 63))) != 0;
        for (int v = 0; v < Plane; v++)
        for (int word = 0; word < Words; word++)
        {
            while (rows[v * Words + word] != 0)
            {
                int u = word * 64 + BitOperations.TrailingZeroCount(rows[v * Words + word]);
                int width = 1;
                while (u + width < Plane && Has(u + width, v)) width++;
                int height = 1;
                for (; v + height < Plane; height++)
                {
                    int x = u;
                    while (x < u + width && Has(x, v + height)) x++;
                    if (x < u + width) break;
                }
                for (int y = v; y < v + height; y++)
                for (int x = u; x < u + width; x++)
                    rows[y * Words + (x >> 6)] &= ~(1UL << (x & 63));
                AddQuad(output, surface.Face, surface.Slice, u, v, width, height, surface.Layer,
                    surface.Sunlight / 7f, surface.BlockLight / 255f, regionOffsetX, regionOffsetY, regionOffsetZ);
            }
        }
    }

    private static PackedVoxelVertex[] DetailVertices(BakedBlockShape shape, int[]? layers) =>
        VoxelShapeGeometryCache.Shared.GetOrAdd(shape, layers, () => CreateDetail(shape, layers));

    private static PackedVoxelVertex[] CreateDetail(BakedBlockShape shape, int[]? layers)
    {
        var vertices = new List<PackedVoxelVertex>(shape.DetailQuadCount * 4);
        foreach (BakedQuad quad in shape.Quads)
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
