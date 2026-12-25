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
    private void DrainUrgentChunkBuilds()
    {
        if (!_renderChunksEnabled || _urgentChunkBuilds.Count == 0 || !_openGlAvailable) return;
        Point3D camera = GetBuildPriorityCameraPosition();
        int cameraChunkX = (int)Math.Floor(camera.X / RenderChunkSize);
        int cameraChunkY = (int)Math.Floor(camera.Y / RenderChunkSize);
        int cameraChunkZ = (int)Math.Floor(camera.Z / RenderChunkSize);
        int horizontalRadiusChunks = HorizontalRenderDistanceChunks;
        int verticalRadiusChunks = VerticalRenderDistanceChunks;
        foreach (var key in _urgentChunkBuilds
            .Where(key => IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                horizontalRadiusChunks, verticalRadiusChunks))
            .OrderBy(key => ChunkDistanceMath.GetChunkCenterDistanceSquared(
                key.X, key.Y, key.Z,
                camera.X, camera.Y, camera.Z,
                RenderChunkSize))
            .ThenBy(key => key.Y)
            .ThenBy(key => key.Z)
            .ThenBy(key => key.X)
            .ToArray())
        {
            int active = Volatile.Read(ref _activeChunkBuildJobs);
            int outstanding = Math.Max(_chunkBuildCancellations.Count, active) + _renderBackend.PendingChunkUploadCount;
            if (active >= WorkerSlotLimit || outstanding >= MemoryBudget.MaxLoadsInFlight) break;
            QueueChunkBuild(key, bypassDebounce: true);
        }
        if (_urgentChunkBuilds.Count > 0) ScheduleChunkStreaming();
    }


    // Every voxel class now goes through the same ray-traced voxel backend.
    // The legacy indexed mesh generator remains compiled only as an emergency
    // rollback while Windows GPU visual parity is being accepted.
    private const bool UseUnifiedHierarchicalRayVoxelRendering = true;

    private static RayVoxelChunkData BuildRayVoxelChunkData(
        RenderChunkKey key,
        BlockCellSnapshot[] blockCells,
        IReadOnlyDictionary<string, (bool[] Occupancy, byte[]? Materials, string[]? MaterialIds)> blockShapes,
        SmallBlockSnapshot[] smallCells,
        IReadOnlyList<MicroVoxelRegionDescriptor> compressedRegions,
        IReadOnlyDictionary<string, int> layerBases,
        IReadOnlyDictionary<ushort, int> materialLayerBases,
        byte[] occupancy,
        byte[] ambientLightLevels,
        BlockLightSource[] lightSources,
        CancellationToken token)
    {
        if (blockCells.Length == 0 && smallCells.Length == 0 && compressedRegions.Count == 0)
            return RayVoxelChunkData.Empty;

        const int microChunkSize = RenderChunkSize * 16;
        var builder = new RayVoxelChunkDataBuilder();
        int originX = key.X * RenderChunkSize;
        int originY = key.Y * RenderChunkSize;
        int originZ = key.Z * RenderChunkSize;
        int microOriginX = key.X * microChunkSize;
        int microOriginY = key.Y * microChunkSize;
        int microOriginZ = key.Z * microChunkSize;

        if (UseUnifiedHierarchicalRayVoxelRendering)
        {
            // Ordinary cubes share one full 16³ occupancy template. Their block
            // identity remains in the palette layer, not duplicated in the shape.
            var cubeOccupancy = new bool[RayVoxelShape.VoxelCount];
            Array.Fill(cubeOccupancy, true);

            foreach (BlockCellSnapshot entry in blockCells)
            {
                token.ThrowIfCancellationRequested();
                if (!layerBases.TryGetValue(entry.BlockId, out int defaultLayer))
                    continue;

                int x = entry.Cell.X - originX;
                int y = entry.Cell.Y - originY;
                int z = entry.Cell.Z - originZ;
                if ((uint)x >= RenderChunkSize || (uint)y >= RenderChunkSize || (uint)z >= RenderChunkSize)
                    continue;

                byte blockLight = ComputeBlockLightBucket(entry.Cell, lightSources);
                byte SunlightByte(int face)
                {
                    int bucket = GetFaceAmbientLightLevel(ambientLightLevels, x, y, z, face);
                    return (byte)((Math.Clamp(bucket, 0, 7) * 255 + 3) / 7);
                }

                if (!blockShapes.TryGetValue(entry.BlockId, out var shape))
                {
                    builder.Add("block:cube", x, y, z, cubeOccupancy,
                        palette: checked((ushort)Math.Clamp(defaultLayer, 0, ushort.MaxValue)),
                        blockLight: blockLight,
                        shapeKey: "block:full-cube",
                        sunlightTop: SunlightByte(0),
                        sunlightBottom: SunlightByte(1),
                        sunlightPositiveX: SunlightByte(2),
                        sunlightNegativeX: SunlightByte(3),
                        sunlightPositiveZ: SunlightByte(4),
                        sunlightNegativeZ: SunlightByte(5));
                    continue;
                }

                int palette = defaultLayer;
                int[] materialLayers = Array.Empty<int>();
                if (shape.Materials is { Length: RayVoxelShape.VoxelCount } voxelMaterials &&
                    shape.MaterialIds is { Length: > 0 } materialIds)
                {
                    materialLayers = new int[materialIds.Length];
                    for (int i = 0; i < materialIds.Length; i++)
                        materialLayers[i] = layerBases.TryGetValue(materialIds[i], out int materialLayer)
                            ? materialLayer
                            : defaultLayer;
                    foreach (int materialLayer in materialLayers)
                        palette = Math.Min(palette, materialLayer);

                    var relativeMaterials = new byte[RayVoxelShape.VoxelCount];
                    for (int i = 0; i < relativeMaterials.Length; i++)
                    {
                        if (!shape.Occupancy[i]) continue;
                        int materialIndex = voxelMaterials[i];
                        int materialLayer = (uint)materialIndex < (uint)materialLayers.Length
                            ? materialLayers[materialIndex]
                            : defaultLayer;
                        int relative = Math.Clamp((materialLayer - palette) / 3 + 1, 1, 255);
                        relativeMaterials[i] = (byte)relative;
                    }

                    builder.Add(entry.BlockId, x, y, z, shape.Occupancy, relativeMaterials,
                        palette: checked((ushort)Math.Clamp(palette, 0, ushort.MaxValue)),
                        blockLight: blockLight,
                        shapeKey: "block:shape:" + entry.BlockId,
                        materialIds: materialIds,
                        sunlightTop: SunlightByte(0),
                        sunlightBottom: SunlightByte(1),
                        sunlightPositiveX: SunlightByte(2),
                        sunlightNegativeX: SunlightByte(3),
                        sunlightPositiveZ: SunlightByte(4),
                        sunlightNegativeZ: SunlightByte(5));
                }
                else
                {
                    builder.Add(entry.BlockId, x, y, z, shape.Occupancy,
                        palette: checked((ushort)Math.Clamp(defaultLayer, 0, ushort.MaxValue)),
                        blockLight: blockLight,
                        shapeKey: "block:shape:" + entry.BlockId,
                        sunlightTop: SunlightByte(0),
                        sunlightBottom: SunlightByte(1),
                        sunlightPositiveX: SunlightByte(2),
                        sunlightNegativeX: SunlightByte(3),
                        sunlightPositiveZ: SunlightByte(4),
                        sunlightNegativeZ: SunlightByte(5));
                }
            }
        }

        // Each parent block's 16³ microvoxel grid becomes one shared ray volume.
        // Normal and custom blocks now use the same ray shader when the unified
        // renderer is enabled; the microvoxel pass remains a separate scale layer.
        var microGroups = new Dictionary<(int X, int Y, int Z), int[]>();
        foreach (SmallBlockSnapshot entry in smallCells)
        {
            token.ThrowIfCancellationRequested();
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase))
                continue;

            int x = entry.Cell.X - microOriginX;
            int y = entry.Cell.Y - microOriginY;
            int z = entry.Cell.Z - microOriginZ;
            var group = (x >> 4, y >> 4, z >> 4);
            if (!microGroups.TryGetValue(group, out int[]? layers))
                microGroups.Add(group, layers = new int[RayVoxelShape.VoxelCount]);
            layers[(x & 15) + 16 * ((z & 15) + 16 * (y & 15))] = layerBase + 1;
        }

        HashSet<(int X, int Y, int Z)> hierarchicalPages =
            HierarchicalMicroVoxelRayPayloadBuilder.AddMaterializedRegions(
                builder,
                microGroups,
                occupancy,
                key.X,
                key.Y,
                key.Z,
                (x, y, z) => ComputeBlockLightBucket(new Cell(x, y, z), lightSources),
                token);

        foreach (var (group, layers) in microGroups)
        {
            token.ThrowIfCancellationRequested();
            if (hierarchicalPages.Contains(group))
                continue;

            var (x, y, z) = group;
            if (ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, x, y, z))
                continue;

            int palette = int.MaxValue;
            foreach (int layer in layers)
                if (layer != 0) palette = Math.Min(palette, layer - 1);
            palette = Math.Clamp(palette, 0, ushort.MaxValue);

            var occupied = new bool[RayVoxelShape.VoxelCount];
            var materials = new byte[RayVoxelShape.VoxelCount];
            for (int i = 0; i < layers.Length; i++)
            {
                if (layers[i] == 0) continue;
                occupied[i] = true;
                materials[i] = (byte)(Math.Clamp((int)Math.Round((layers[i] - 1 - palette) / 3.0), 0, 254) + 1);
            }

            builder.Add("micro", x, y, z, occupied, materials,
                palette: (ushort)palette,
                blockLight: ComputeBlockLightBucket(new Cell(key.X * RenderChunkSize + x,
                    key.Y * RenderChunkSize + y, key.Z * RenderChunkSize + z), lightSources),
                shapeKey: "micro:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(materials)));
        }

        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            builder, key.X, key.Y, key.Z, compressedRegions,
            materialLayerBases, occupancy,
            (x, y, z) => ComputeBlockLightBucket(new Cell(x, y, z), lightSources),
            token);

        return builder.Build();
    }


}
