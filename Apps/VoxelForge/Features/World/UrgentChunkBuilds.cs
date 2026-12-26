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


    /// <summary>Adds the loose and compressed microvoxels of one chunk to its ray content.</summary>
    private static void AddMicroVoxels(
        RayChunkAssembler assembler,
        RenderChunkKey key,
        SmallBlockSnapshot[] smallCells,
        IReadOnlyList<MicroVoxelRegionDescriptor> compressedRegions,
        IReadOnlyDictionary<string, int> layerBases,
        IReadOnlyDictionary<ushort, int> materialLayerBases,
        byte[] occupancy,
        CancellationToken token)
    {
        const int microChunkSize = RenderChunkSize * 16;
        foreach (SmallBlockSnapshot entry in smallCells)
        {
            token.ThrowIfCancellationRequested();
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase))
                continue;

            int x = entry.Cell.X - key.X * microChunkSize;
            int y = entry.Cell.Y - key.Y * microChunkSize;
            int z = entry.Cell.Z - key.Z * microChunkSize;
            if (ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, x >> 4, y >> 4, z >> 4))
                continue;
            assembler.Loose(x >> 4, y >> 4, z >> 4)[(x & 15) + 16 * ((z & 15) + 16 * (y & 15))] =
                checked((ushort)(layerBase + 1));
        }

        MicroVoxelRayPayloadBuilder.AddCompressedRegions(
            assembler, key.X, key.Y, key.Z, compressedRegions, materialLayerBases, occupancy, token);
    }
}
