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
            .OrderBy(key =>
            {
                double dx = key.X * RenderChunkSize + RenderChunkSize * 0.5 - camera.X;
                double dy = key.Y * RenderChunkSize + RenderChunkSize * 0.5 - camera.Y;
                double dz = key.Z * RenderChunkSize + RenderChunkSize * 0.5 - camera.Z;
                return dx * dx + dy * dy + dz * dz;
            })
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


    private static RayVoxelChunkData BuildRayVoxelChunkData(
        RenderChunkKey key,
        SmallBlockSnapshot[] smallCells,
        IReadOnlyDictionary<string, int> layerBases,
        byte[] occupancy,
        BlockLightSource[] lightSources,
        CancellationToken token)
    {
        if (smallCells.Length == 0)
            return RayVoxelChunkData.Empty;

        const int microChunkSize = RenderChunkSize * 16;
        var builder = new RayVoxelChunkDataBuilder();
        int originX = key.X * microChunkSize;
        int originY = key.Y * microChunkSize;
        int originZ = key.Z * microChunkSize;

        // Each parent block's 16³ microvoxel grid becomes one shared ray volume.
        // Normal and custom block geometry no longer passes through this shader.
        var microGroups = new Dictionary<(int X, int Y, int Z), int[]>();
        foreach (SmallBlockSnapshot entry in smallCells)
        {
            token.ThrowIfCancellationRequested();
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase))
                continue;

            int x = entry.Cell.X - originX;
            int y = entry.Cell.Y - originY;
            int z = entry.Cell.Z - originZ;
            var group = (x >> 4, y >> 4, z >> 4);
            if (!microGroups.TryGetValue(group, out int[]? layers))
                microGroups.Add(group, layers = new int[RayVoxelShape.VoxelCount]);
            layers[(x & 15) + 16 * ((z & 15) + 16 * (y & 15))] = layerBase + 1;
        }

        foreach (var (group, layers) in microGroups)
        {
            token.ThrowIfCancellationRequested();
            var (x, y, z) = group;
            if (IsBuried(x, y, z)) continue;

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

        return builder.Build();

        bool IsBuried(int x, int y, int z) =>
            IsChunkOccupied(occupancy, x + 1, y, z) && IsChunkOccupied(occupancy, x - 1, y, z) &&
            IsChunkOccupied(occupancy, x, y + 1, z) && IsChunkOccupied(occupancy, x, y - 1, z) &&
            IsChunkOccupied(occupancy, x, y, z + 1) && IsChunkOccupied(occupancy, x, y, z - 1);
    }

}
