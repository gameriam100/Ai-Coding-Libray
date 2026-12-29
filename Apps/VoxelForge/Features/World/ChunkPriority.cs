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
    private Point3D GetBuildPriorityCameraPosition()
    {
        if (_isInteractive) return _cameraEye;
        // Orbiting changes the camera position without changing the viewed region.
        // Keep chunk streaming and build priority anchored to the stable world focus.
        return _focus;
    }

    private void QueueEditedChunkBuilds(HashSet<RenderChunkKey> dirty, RenderChunkKey[] primaryChunks)
    {
        if (dirty.Count == 0) return;
        Point3D camera = GetBuildPriorityCameraPosition();
        double DistanceSquared(RenderChunkKey key) =>
            ChunkDistanceMath.GetChunkCenterDistanceSquared(
                key.X, key.Y, key.Z,
                camera.X, camera.Y, camera.Z,
                RenderChunkSize);

        // The chunk containing the actual edit is built first; boundary-neighbor
        // chunks follow in camera-distance order so the changed block appears first.
        var primary = primaryChunks.Where(dirty.Contains).Distinct().ToArray();
        var ordered = primary
            .Concat(dirty.Except(primary)
                .OrderBy(DistanceSquared)
                .ThenBy(key => key.Y)
                .ThenBy(key => key.Z)
                .ThenBy(key => key.X))
            .Distinct()
            .ToArray();
        foreach (var key in ordered) QueueChunkBuild(key, bypassDebounce: true);
    }

    private void RemoveChunkVisual(RenderChunkKey key, bool invalidateViewport = true)
    {
        _chunkDirtySince.Remove(key);
        _chunkBuildVersions.Advance(key);
        _chunkMeshesKnown.Remove(key);
        _chunkMeshesStale.Remove(key);
        _chunkMeshesRefused.Remove(key);
        _farOnlyChunks.Remove(key);
        _rayFallbackChunks.Remove(key);
        _meshCache.Remove(CacheKey(key));
        SetChunkBytes(key, 0);
        if (_chunkBuildCancellations.Remove(key, out var pending))
        {
            try { pending.Cancel(); } catch (ObjectDisposedException) { }
        }
        _renderBackend.RemoveChunk(key.X, key.Y, key.Z);
        if (invalidateViewport) RequestViewportRender();
    }

    private void CancelObsoleteChunkBuild(RenderChunkKey key)
    {
        if (!_chunkBuildCancellations.TryGetValue(key, out var cancellation)) return;
        _urgentChunkBuilds.Add(key);
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

}
