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
    private static bool IsChunkOccupied(byte[] occupancy, int x, int y, int z) =>
        ChunkOccupancyRules.IsOccupied(occupancy, x, y, z);

    private static void BuildPlainBlockVertices(
        RenderChunkKey key, BlockCellSnapshot[] cells, byte[] occupancy,
        IReadOnlyDictionary<string, int> layerBases, bool greedyMeshing, bool cullHiddenFaces,
        List<PackedVoxelVertex> output, FarChunkBuilder far, CancellationToken token)
    {
        var materials = new ushort[RenderChunkSize * RenderChunkSize * RenderChunkSize];
        foreach (BlockCellSnapshot entry in cells)
        {
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase)) continue;
            int x = entry.Cell.X - key.X * RenderChunkSize;
            int y = entry.Cell.Y - key.Y * RenderChunkSize;
            int z = entry.Cell.Z - key.Z * RenderChunkSize;
            materials[x + RenderChunkSize * (y + RenderChunkSize * z)] = (ushort)(layerBase + 1);
            far.SetCube(x, y, z, (ushort)(layerBase + 1));
        }
        var quads = new List<GreedyMeshQuad>();
        BinaryGreedyMesher.Mesh(RenderChunkSize, materials, occupancy, quads, cullHiddenFaces,
            greedyMeshing ? BinaryGreedyMesher.MaxUvQuadSize : 1, token);
        CubeFaceVertices.Append(output, quads,
            (key.X & 1) * RenderChunkSize, (key.Y & 1) * RenderChunkSize, (key.Z & 1) * RenderChunkSize);
    }

    /// <summary>
    /// Simple shapes, and a chunk's complex ones when they are few, are meshed with their
    /// interior faces; the rest go to the ray volume, where their neighbours still cull
    /// against them.
    /// </summary>
    private int BuildCustomBlocks(
        RenderChunkKey key, List<BakedBlockInstance> instances,
        IReadOnlyDictionary<string, BakedCustomShapeSnapshot> customShapes,
        byte[] occupancy, BakedBlockShape?[] shapeAt,
        IReadOnlyDictionary<string, int> layerBases, bool cullHiddenFaces, bool rayProxyRenderingEnabled,
        List<PackedVoxelVertex> output, RayChunkAssembler assembler, HashSet<int> rayCells,
        FarChunkBuilder far, CancellationToken token)
    {
        var placements = new List<BakedPlacement>(instances.Count);
        var materialLayersByShape = new Dictionary<BakedBlockShape, int[]>();
        var definitions = new Dictionary<BakedBlockShape, BakedCustomShapeSnapshot>();
        var farLayersByShape = new Dictionary<BakedBlockShape, int>();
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
            definitions[instance.Shape] = customShapes[instance.BlockId];
            if (!farLayersByShape.ContainsKey(instance.Shape))
                farLayersByShape.Add(instance.Shape,
                    layerBases.TryGetValue(instance.BlockId + FarShapePicture.IdSuffix, out int far1) ? far1 : -1);
            placements.Add(new BakedPlacement(
                instance.Cell.X - key.X * RenderChunkSize,
                instance.Cell.Y - key.Y * RenderChunkSize,
                instance.Cell.Z - key.Z * RenderChunkSize,
                layerBase, instance.Shape, materialLayers));
        }

        var meshed = new List<BakedPlacement>(placements.Count);
        var ray = new List<BakedPlacement>();
        BakedChunkMesher.Split(placements, meshed, ray,
            BakedChunkMesher.ComplexQuadBudget(_hardwareTuning.Tier));

        // One lookup per shape and base layer in this chunk, not one per placed block.
        var entries = new Dictionary<(BakedBlockShape, int), RayShapeEntry?>();
        RayShapeEntry? EntryFor(in BakedPlacement p)
        {
            if (entries.TryGetValue((p.Shape, p.LayerBase), out RayShapeEntry? found)) return found;
            BakedCustomShapeSnapshot d = definitions[p.Shape];
            return entries[(p.Shape, p.LayerBase)] = RayShapeCache.For(d.Occupancy, d.Materials,
                p.LayerBase, p.Layers, farLayersByShape[p.Shape]);
        }

        // Ray shapes reach the far chunk through the assembler, merged with microvoxels.
        foreach (BakedPlacement placement in meshed)
        {
            EntryFor(placement)?.AddTo(far, placement.X, placement.Y, placement.Z);
        }

        bool Solid(int x, int y, int z) => IsChunkOccupied(occupancy, x, y, z);
        BakedBlockShape? ShapeAt(int x, int y, int z) => shapeAt[x + 1 + 18 * (y + 1 + 18 * (z + 1))];
        FarChunkBuilder? fallbackFar = rayProxyRenderingEnabled ? null : new FarChunkBuilder();
        int fallbackPlacementCount = 0;
        foreach (BakedPlacement placement in ray)
        {
            token.ThrowIfCancellationRequested();
            rayCells.Add(placement.X + 16 * (placement.Y + 16 * placement.Z));
            if (cullHiddenFaces && BakedChunkMesher.IsBuried(placement, Solid, ShapeAt)) continue;
            if (EntryFor(placement) is not { } entry) continue;
            if (fallbackFar is null)
                assembler.Add(placement.X, placement.Y, placement.Z, entry);
            else
            {
                entry.AddTo(far, placement.X, placement.Y, placement.Z);
                entry.AddTo(fallbackFar, placement.X, placement.Y, placement.Z);
                fallbackPlacementCount++;
            }
        }

        int offsetX = (key.X & 1) * RenderChunkSize;
        int offsetY = (key.Y & 1) * RenderChunkSize;
        int offsetZ = (key.Z & 1) * RenderChunkSize;
        int fallbackVertexCount = 0;
        if (fallbackFar is not null && fallbackPlacementCount > 0)
        {
            ChunkLifecycleRecorder.Record("ray-fallback-start", (key.X, key.Y, key.Z),
                fallbackPlacementCount, 0, "representation=bounded-chunk-mesh");
            try
            {
                FarChunk fallbackChunk = fallbackFar.Build();
                PackedVoxelVertex[] fallbackVertices = fallbackChunk.IsEmpty
                    ? Array.Empty<PackedVoxelVertex>()
                    : FarRegionMesher.BuildChunkFallback(fallbackChunk, key.X, key.Y, key.Z, token);
                output.AddRange(fallbackVertices);
                fallbackVertexCount = fallbackVertices.Length;
                ChunkLifecycleRecorder.Record("ray-fallback-built", (key.X, key.Y, key.Z),
                    fallbackPlacementCount, fallbackVertexCount,
                    $"representation=bounded-chunk-mesh; meshAfter={output.Count}");
            }
            catch (Exception exception)
            {
                ChunkLifecycleRecorder.Record("ray-fallback-failed", (key.X, key.Y, key.Z),
                    fallbackPlacementCount, fallbackVertexCount,
                    $"{exception.GetType().Name}: {exception.Message}");
                throw;
            }
        }
        BakedChunkMesher.Build(meshed, Solid, ShapeAt, static (_, _, _, _) => 7, cullHiddenFaces,
            offsetX, offsetY, offsetZ, output, token);
        return fallbackVertexCount;
    }

    private static Cell OffsetCell(Cell cell, int axis, int amount) => axis switch
    {
        0 => cell with { X = cell.X + amount },
        1 => cell with { Y = cell.Y + amount },
        _ => cell with { Z = cell.Z + amount }
    };

    private static double PointAxisValue(Point3D point, int axis) => axis switch { 0 => point.X, 1 => point.Y, _ => point.Z };
    private static double VectorAxisValue(Vector3D vector, int axis) => axis switch { 0 => vector.X, 1 => vector.Y, _ => vector.Z };

}
