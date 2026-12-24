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
    private void RefreshChunksForCells(IEnumerable<Cell> changedCells, bool immediateBuild = true, int chunkPadding = 0)
    {
        var changed = changedCells.Distinct().ToArray();
        if (changed.Length == 0) return;
        if (changed.Any(cell => _lightSourceCellsPendingRefresh.Remove(cell)))
            chunkPadding = Math.Max(chunkPadding, 1);

        var primaryChunks = changed.Select(GetRenderChunkKey).Distinct().ToArray();
        var dirty = new HashSet<RenderChunkKey>();
        foreach (var cell in changed)
        {
            var key = GetRenderChunkKey(cell);
            dirty.Add(key);
            int padding = Math.Clamp(chunkPadding, 0, 2);
            for (int ox = -padding; ox <= padding; ox++)
            for (int oy = -padding; oy <= padding; oy++)
            for (int oz = -padding; oz <= padding; oz++)
                if (ox != 0 || oy != 0 || oz != 0)
                    dirty.Add(key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz });
            int lx = FloorMod(cell.X, RenderChunkSize);
            int ly = FloorMod(cell.Y, RenderChunkSize);
            int lz = FloorMod(cell.Z, RenderChunkSize);
            int minDx = lx == 0 ? -1 : 0, maxDx = lx == RenderChunkSize - 1 ? 1 : 0;
            int minDy = ly == 0 ? -1 : 0, maxDy = ly == RenderChunkSize - 1 ? 1 : 0;
            int minDz = lz == 0 ? -1 : 0, maxDz = lz == RenderChunkSize - 1 ? 1 : 0;
            // Corner ambient occlusion can cross chunk edges diagonally. Rebuild only
            // the neighboring chunks whose face/edge/corner actually touches this cell.
            for (int ox = minDx; ox <= maxDx; ox++)
            for (int oy = minDy; oy <= maxDy; oy++)
            for (int oz = minDz; oz <= maxDz; oz++)
                if (ox != 0 || oy != 0 || oz != 0)
                    dirty.Add(key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz });
        }
        dirty.RemoveWhere(key => key.Y < 0 || key.Y * RenderChunkSize >= WorldHeight);
        if (dirty.Count == 0) return;

        _voxelRevision++;
        CancelConnectedPreviewRequest();
        _lastPreviewSignature = null;
        DateTime dirtyAt = DateTime.UtcNow;
        foreach (var key in dirty)
        {
            // Invalidate stale CPU results and cancel work that can no longer be
            // published. Debouncing/coalescing keeps rapid edit strokes to the newest
            // snapshot instead of allowing obsolete meshes to consume CPU.
            _chunkBuildVersions.Advance(key);
            _chunkMeshesKnown.Remove(key);
            _renderBackend.CancelPendingChunkUpload(key.X, key.Y, key.Z);
            CancelObsoleteChunkBuild(key);

            if (HasRenderableCells(key))
                _chunkDirtySince[key] = dirtyAt;
            else
            {
                _chunkDirtySince.Remove(key);
                _urgentChunkBuilds.Remove(key);
                RemoveChunkVisual(key);
            }
        }

        _chunkBuildQueueDirty = true;
        UpdateStats();
        // Avoid rebuilding brush previews during first-person movement/edit strokes.
        if (!_isInteractive) UpdatePreview(_lastPreviewPoint);

        if (immediateBuild)
        {
            QueueEditedChunkBuilds(dirty, primaryChunks);
            // This publishes the chunk list only if an occupied chunk was added/removed.
            UpdateChunkVisibility();
        }
        else
        {
            UpdateChunkVisibility();
            _chunkBuildDebounceTimer.Stop();
            _chunkBuildDebounceTimer.Start();
        }
        OpenGlViewport?.InvalidateVisual();
    }

    private void RefreshChunksForMicroCells(IEnumerable<MicroCell> changedCells, bool immediateBuild = true)
    {
        const int microChunkSize = RenderChunkSize * 16;
        var changed = changedCells.Distinct().ToArray();
        var primaryChunks = changed.Select(GetRenderChunkKey).Distinct().ToArray();
        var dirty = new HashSet<RenderChunkKey>();
        foreach (var cell in changed)
        {
            var key = GetRenderChunkKey(cell);
            dirty.Add(key);
            int lx = FloorMod(cell.X, microChunkSize);
            int ly = FloorMod(cell.Y, microChunkSize);
            int lz = FloorMod(cell.Z, microChunkSize);
            int minDx = lx == 0 ? -1 : 0, maxDx = lx == microChunkSize - 1 ? 1 : 0;
            int minDy = ly == 0 ? -1 : 0, maxDy = ly == microChunkSize - 1 ? 1 : 0;
            int minDz = lz == 0 ? -1 : 0, maxDz = lz == microChunkSize - 1 ? 1 : 0;
            for (int ox = minDx; ox <= maxDx; ox++)
            for (int oy = minDy; oy <= maxDy; oy++)
            for (int oz = minDz; oz <= maxDz; oz++)
            {
                var neighbor = key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz };
                if (neighbor.Y < 0 || neighbor.Y * RenderChunkSize >= WorldHeight) continue;
                dirty.Add(neighbor);
            }
        }
        if (dirty.Count == 0) return;
        _voxelRevision++;
        CancelConnectedPreviewRequest();
        _lastPreviewSignature = null;
        DateTime dirtyAt = DateTime.UtcNow;
        foreach (var key in dirty)
        {
            // Preserve the previous mesh until the updated microblock mesh is ready.
            // Only chunks that have become empty are removed immediately.
            _chunkBuildVersions.Advance(key);
            _chunkMeshesKnown.Remove(key);
            // Coalesce rapid micro-block edits and cancel a superseded worker.
            CancelObsoleteChunkBuild(key);
            if (HasRenderableCells(key))
            {
                _chunkDirtySince[key] = dirtyAt;
            }
            else
            {
                _chunkDirtySince.Remove(key);
                RemoveChunkVisual(key);
            }
        }
        _chunkBuildQueueDirty = true;
        UpdateStats();
        UpdatePreview(_lastPreviewPoint);
        if (immediateBuild)
        {
            QueueEditedChunkBuilds(dirty, primaryChunks);
            // The chunk manifest already records occupancy changes. A forced update
            // would also trigger a full world-wide priority re-sort for ordinary edits.
            UpdateChunkVisibility();
            if (!_chunkBuildDebounceTimer.IsEnabled) _chunkBuildDebounceTimer.Start();
        }
        else
        {
            UpdateChunkVisibility();
            _chunkBuildDebounceTimer.Stop();
            _chunkBuildDebounceTimer.Start();
        }
    }

}
