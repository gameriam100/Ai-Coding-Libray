using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;
public partial class MainWindow
{
    private static bool IsChunkOccupied(byte[] occupancy, int x, int y, int z)
    {
        int ix = x + 1, iy = y + 1, iz = z + 1;
        if ((uint)ix >= 18 || (uint)iy >= 18 || (uint)iz >= 18) return false;
        return occupancy[ix + 18 * (iy + 18 * iz)] != 0;
    }

    [System.Runtime.CompilerServices.InlineArray(RenderChunkSize)]
    private struct SurfaceRows
    {
        private ushort _element0;
    }

    private static void BuildGreedyChunkVertices(
        RenderChunkKey key, BlockCellSnapshot[] cells, byte[] occupancy,
        byte[] ambientLightLevels, BlockLightSource[] lightSources,
        IReadOnlyDictionary<string, int> layerBases, bool greedyMeshing, bool cullHiddenFaces,
        bool ambientOcclusionEnabled, bool sunlightShadingEnabled,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, CancellationToken token)
    {
        // Inline row storage keeps each face mask inside its dictionary entry,
        // avoiding one ushort[] allocation for every block/face/light surface.
        var surfaces = new Dictionary<SurfaceKey, SurfaceRows>(Math.Min(4096, Math.Max(16, cells.Length)));
        int exposedFaceCount = 0;
        foreach (var entry in cells)
        {
            token.ThrowIfCancellationRequested();
            Cell c = entry.Cell;
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase)) continue;
            int x = c.X - key.X * RenderChunkSize;
            int y = c.Y - key.Y * RenderChunkSize;
            int z = c.Z - key.Z * RenderChunkSize;
            // Cull faces before computing skylight. Fully enclosed blocks contribute
            // no geometry and therefore need no skylight lookup or light bucket.
            byte exposedFaces = 0;
            for (int face = 0; face < 6; face++)
            {
                bool hidden = cullHiddenFaces && (face switch
                {
                    0 => IsChunkOccupied(occupancy, x, y + 1, z),
                    1 => IsChunkOccupied(occupancy, x, y - 1, z),
                    2 => IsChunkOccupied(occupancy, x + 1, y, z),
                    3 => IsChunkOccupied(occupancy, x - 1, y, z),
                    4 => IsChunkOccupied(occupancy, x, y, z + 1),
                    _ => IsChunkOccupied(occupancy, x, y, z - 1)
                });
                if (!hidden)
                {
                    exposedFaces |= (byte)(1 << face);
                    exposedFaceCount++;
                }
            }
            if (exposedFaces == 0) continue;

            byte blockLightBucket = ComputeBlockLightBucket(c, lightSources);
            for (int face = 0; face < 6; face++)
            {
                if ((exposedFaces & (1 << face)) == 0) continue;
                // Sample connected-air light directly outside each face.
                // Exterior surfaces stay bright; cave interiors fade from openings.
                int sunlightBucket = sunlightShadingEnabled
                    ? GetFaceAmbientLightLevel(ambientLightLevels, x, y, z, face)
                    : 7;
                int plane, u, v;
                switch (face)
                {
                    case 0: plane = y + 1; u = x; v = z; break;
                    case 1: plane = y; u = x; v = z; break;
                    case 2: plane = x + 1; u = z; v = y; break;
                    case 3: plane = x; u = z; v = y; break;
                    case 4: plane = z + 1; u = x; v = y; break;
                    default: plane = z; u = x; v = y; break;
                }
                // The atlas layer is the actual material identity for this face.
                // Different block IDs can therefore share a greedy mask when their
                // face texture, orientation, plane, and lighting are identical.
                int textureLayer = layerBase + (face switch { 0 => 0, 1 => 1, _ => 2 });
                var surfaceKey = new SurfaceKey(textureLayer, face, plane, sunlightBucket, blockLightBucket);
                ref SurfaceRows rows = ref CollectionsMarshal.GetValueRefOrAddDefault(surfaces, surfaceKey, out _);
                rows[v] |= (ushort)(1 << u);
            }
        }

        // Reserve once using exposed-face count; the shared list also receives
        // microblock vertices so neither mesh path needs a temporary output array.
        int estimatedVertices = (int)Math.Clamp((long)exposedFaceCount * 12L / 11L, 64L, 1_048_576L);
        output.EnsureCapacity(checked(output.Count + estimatedVertices));
        Span<float> cornerAo = stackalloc float[4];
        foreach (var surface in surfaces)
        {
            token.ThrowIfCancellationRequested();
            int textureLayer = surface.Key.TextureLayer;
            SurfaceRows rows = surface.Value;
            for (int v = 0; v < RenderChunkSize; v++)
            {
                for (int u = 0; u < RenderChunkSize; u++)
                {
                    ushort bit = (ushort)(1 << u);
                    if ((rows[v] & bit) == 0) continue;
                    int width = 1;
                    if (greedyMeshing)
                        while (u + width < RenderChunkSize && (rows[v] & (1 << (u + width))) != 0) width++;
                    int widthMask = ((1 << width) - 1) << u;
                    int height = 1;
                    if (greedyMeshing)
                        while (v + height < RenderChunkSize && (rows[v + height] & widthMask) == widthMask) height++;
                    for (int dy = 0; dy < height; dy++) rows[v + dy] = (ushort)(rows[v + dy] & ~widthMask);

                    var quad = CreateGreedyQuad(surface.Key.Face, surface.Key.Plane, u, v, width, height);
                    if (ambientOcclusionEnabled)
                        ComputeGreedyCornerAo(quad, surface.Key.Face, key, occupancy, cornerAo);
                    else
                        cornerAo.Fill(1f);
                    // Store each quad corner once; BuildPacked creates the six triangle indices.
                    for (int i = 0; i < 4; i++)
                    {
                        int vertexIndex = i;
                        Point3D point = quad.GetPoint(vertexIndex);
                        Point uv = quad.GetUv(vertexIndex);
                        float ao = cornerAo[vertexIndex];
                        output.Add(PackedVoxelVertexBuilder.PackVertex(
                            (float)point.X, (float)point.Y, (float)point.Z,
                            (float)quad.Normal.X, (float)quad.Normal.Y, (float)quad.Normal.Z,
                            (float)uv.X, (float)uv.Y, textureLayer, ao,
                            surface.Key.SunlightBucket / 7f,
                            regionOffsetX, regionOffsetY, regionOffsetZ,
                            surface.Key.BlockLightBucket / 255f));
                    }
                }
            }
        }
    }

    private static int BuildBakedBlockVertices(
        RenderChunkKey key, List<BakedBlockInstance> instances, byte[] occupancy, BakedBlockShape?[] shapeAt,
        IReadOnlyDictionary<string, int> layerBases, bool cullHiddenFaces,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, List<PackedVoxelVertex> detailOutput, CancellationToken token)
    {
        var placements = new List<BakedPlacement>(instances.Count);
        var materialLayersByShape = new Dictionary<BakedBlockShape, int[]>();
        foreach (BakedBlockInstance instance in instances)
        {
            if (!layerBases.TryGetValue(instance.BlockId, out int layerBase)) continue;
            int[]? materialLayers = null;
            if (instance.Shape.Materials is { } materialIds)
            {
                if (!materialLayersByShape.TryGetValue(instance.Shape, out materialLayers))
                {
                    materialLayers = new int[materialIds.Length];
                    for (int i = 0; i < materialIds.Length; i++)
                        materialLayers[i] = layerBases.TryGetValue(materialIds[i], out int colorLayer)
                            ? colorLayer : layerBase;
                    materialLayersByShape.Add(instance.Shape, materialLayers);
                }
            }
            placements.Add(new BakedPlacement(
                instance.Cell.X - key.X * RenderChunkSize,
                instance.Cell.Y - key.Y * RenderChunkSize,
                instance.Cell.Z - key.Z * RenderChunkSize,
                layerBase, instance.Shape, materialLayers));
        }
        return BakedChunkMesher.Build(placements,
            (x, y, z) => IsChunkOccupied(occupancy, x, y, z),
            (x, y, z) => shapeAt[x + 1 + 18 * (y + 1 + 18 * (z + 1))],
            static (_, _, _, _) => 7,
            cullHiddenFaces, regionOffsetX, regionOffsetY, regionOffsetZ, output, detailOutput, token);
    }

    private static void BuildSmallBlockChunkVertices(RenderChunkKey key, SmallBlockSnapshot[] cells,
        HashSet<MicroCell> microOccupancy, HashSet<Cell> blockOccupancy,
        IReadOnlyDictionary<string, int> layerBases,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, CancellationToken token)
    {
        const int microChunkSize = RenderChunkSize * 16;
        const float microSize = 1f / 16f;
        int originX = key.X * microChunkSize;
        int originY = key.Y * microChunkSize;
        int originZ = key.Z * microChunkSize;

        // Build one sparse face mask per material/face/plane. This is the same
        // greedy surface strategy used by full-size blocks, scaled to 256 cells.
        // A row is four ulongs so a complete 256-cell row needs no per-cell object.
        var surfaces = new Dictionary<(int Layer, int Face, int Plane), Dictionary<int, ulong[]>>();
        for (int index = 0; index < cells.Length; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            SmallBlockSnapshot entry = cells[index];
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase)) continue;

            int x = entry.Cell.X - originX;
            int y = entry.Cell.Y - originY;
            int z = entry.Cell.Z - originZ;
            for (int face = 0; face < 6; face++)
            {
                MicroCell neighbor = face switch
                {
                    0 => entry.Cell with { Y = entry.Cell.Y + 1 },
                    1 => entry.Cell with { Y = entry.Cell.Y - 1 },
                    2 => entry.Cell with { X = entry.Cell.X + 1 },
                    3 => entry.Cell with { X = entry.Cell.X - 1 },
                    4 => entry.Cell with { Z = entry.Cell.Z + 1 },
                    _ => entry.Cell with { Z = entry.Cell.Z - 1 }
                };
                if (microOccupancy.Contains(neighbor) || blockOccupancy.Contains(ToBlockCell(neighbor)))
                    continue;

                int plane, u, v;
                switch (face)
                {
                    case 0: plane = y + 1; u = x; v = z; break;
                    case 1: plane = y; u = x; v = z; break;
                    case 2: plane = x + 1; u = z; v = y; break;
                    case 3: plane = x; u = z; v = y; break;
                    case 4: plane = z + 1; u = x; v = y; break;
                    default: plane = z; u = x; v = y; break;
                }

                int textureLayer = layerBase + (face switch { 0 => 0, 1 => 1, _ => 2 });
                var surfaceKey = (textureLayer, face, plane);
                if (!surfaces.TryGetValue(surfaceKey, out Dictionary<int, ulong[]>? rows))
                    surfaces[surfaceKey] = rows = new Dictionary<int, ulong[]>();
                if (!rows.TryGetValue(v, out ulong[]? bits))
                    rows[v] = bits = new ulong[4];
                bits[u >> 6] |= 1UL << (u & 63);
            }
        }

        output.EnsureCapacity(checked(output.Count + Math.Max(64, Math.Min(1_048_576, cells.Length * 2))));
        foreach (var surface in surfaces)
        {
            token.ThrowIfCancellationRequested();
            Dictionary<int, ulong[]> rows = surface.Value;
            int face = surface.Key.Face;
            int plane = surface.Key.Plane;
            int textureLayer = surface.Key.Layer;
            for (int v = 0; v < microChunkSize; v++)
            {
                if (!rows.TryGetValue(v, out ulong[]? row)) continue;
                for (int u = 0; u < microChunkSize; u++)
                {
                    ulong bit = 1UL << (u & 63);
                    int word = u >> 6;
                    if ((row[word] & bit) == 0) continue;

                    int width = 1;
                    while (u + width < microChunkSize)
                    {
                        int next = u + width;
                        if ((row[next >> 6] & (1UL << (next & 63))) == 0) break;
                        width++;
                    }

                    int height = 1;
                    while (v + height < microChunkSize &&
                        rows.TryGetValue(v + height, out ulong[]? nextRow) &&
                        HasMicroRun(nextRow, u, width))
                        height++;

                    ulong[] clearMask = CreateMicroRunMask(u, width);
                    for (int dy = 0; dy < height; dy++)
                    {
                        ulong[] occupiedRow = rows[v + dy];
                        for (int wordIndex = 0; wordIndex < 4; wordIndex++)
                            occupiedRow[wordIndex] &= ~clearMask[wordIndex];
                    }

                    GreedyQuad quad = CreateGreedyQuad(face, plane, u, v, width, height);
                    int offsetU = face is 3 or 5 ? (16 - (u + width) % 16) % 16 : u % 16;
                    int offsetV = v % 16;
                    for (int vertex = 0; vertex < 4; vertex++)
                    {
                        Point3D point = quad.GetPoint(vertex);
                        Point uv = quad.GetUv(vertex);
                        output.Add(PackedVoxelVertexBuilder.PackVertex(
                            (float)point.X * microSize, (float)point.Y * microSize, (float)point.Z * microSize,
                            (float)quad.Normal.X, (float)quad.Normal.Y, (float)quad.Normal.Z,
                            (float)(uv.X + offsetU) * microSize, (float)(uv.Y + offsetV) * microSize, textureLayer, 1f, 1f,
                            regionOffsetX, regionOffsetY, regionOffsetZ));
                    }
                }
            }
        }
    }

}
