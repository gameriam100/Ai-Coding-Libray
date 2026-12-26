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
        List<PackedVoxelVertex> output, CancellationToken token)
    {
        var materials = new ushort[RenderChunkSize * RenderChunkSize * RenderChunkSize];
        foreach (BlockCellSnapshot entry in cells)
        {
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase)) continue;
            int x = entry.Cell.X - key.X * RenderChunkSize;
            int y = entry.Cell.Y - key.Y * RenderChunkSize;
            int z = entry.Cell.Z - key.Z * RenderChunkSize;
            materials[x + RenderChunkSize * (y + RenderChunkSize * z)] = (ushort)(layerBase + 1);
        }
        var quads = new List<GreedyMeshQuad>();
        BinaryGreedyMesher.Mesh(RenderChunkSize, materials, occupancy, quads, cullHiddenFaces,
            greedyMeshing ? BinaryGreedyMesher.MaxUvQuadSize : 1, token);
        CubeFaceVertices.Append(output, quads,
            (key.X & 1) * RenderChunkSize, (key.Y & 1) * RenderChunkSize, (key.Z & 1) * RenderChunkSize);
    }

    private static int BuildBakedBlockVertices(
        RenderChunkKey key, List<BakedBlockInstance> instances, byte[] occupancy, BakedBlockShape?[] shapeAt,
        IReadOnlyDictionary<string, int> layerBases, bool cullHiddenFaces,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, List<PackedVoxelVertex> detailOutput, CancellationToken token,
        List<DetailBatch> batches)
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
            cullHiddenFaces, regionOffsetX, regionOffsetY, regionOffsetZ, output, detailOutput, token, batches);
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
