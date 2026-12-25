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
        RefreshDirtyChunkSet(
            dirty, primaryChunks, immediateBuild,
            updatePreview: !_isInteractive,
            startDebounceOnImmediate: false);
    }

    // Rectangular selection fills/clears already know their inclusive bounds.
    // Derive the complete set of touched render chunks and their boundary halo
    // directly from those bounds instead of re-walking every changed voxel.
    private void RefreshChunksForBounds(
        Cell min, Cell max, bool immediateBuild = true, int chunkPadding = 0)
    {
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
            return;

        int lightCells = _lightSourceCellsPendingRefresh.RemoveWhere(cell =>
            cell.X >= min.X && cell.X <= max.X &&
            cell.Y >= min.Y && cell.Y <= max.Y &&
            cell.Z >= min.Z && cell.Z <= max.Z);
        if (lightCells > 0)
            chunkPadding = Math.Max(chunkPadding, 1);

        ChunkKeyBounds affected = ChunkRangeMath.GetAffectedChunkBounds(
            min, max, RenderChunkSize, chunkPadding);
        int primaryMinX = FloorDiv16(min.X);
        int primaryMinY = FloorDiv16(min.Y);
        int primaryMinZ = FloorDiv16(min.Z);
        int primaryMaxX = FloorDiv16(max.X);
        int primaryMaxY = FloorDiv16(max.Y);
        int primaryMaxZ = FloorDiv16(max.Z);

        var dirty = new HashSet<RenderChunkKey>();
        var primary = new List<RenderChunkKey>();
        for (int y = affected.MinY; y <= affected.MaxY; y++)
        {
            if (y < 0 || y * RenderChunkSize >= WorldHeight)
                continue;

            for (int z = affected.MinZ; z <= affected.MaxZ; z++)
            for (int x = affected.MinX; x <= affected.MaxX; x++)
            {
                var key = new RenderChunkKey(x, y, z);
                dirty.Add(key);
                if (x >= primaryMinX && x <= primaryMaxX &&
                    y >= primaryMinY && y <= primaryMaxY &&
                    z >= primaryMinZ && z <= primaryMaxZ)
                    primary.Add(key);
            }
        }

        RefreshDirtyChunkSet(
            dirty, primary.ToArray(), immediateBuild,
            updatePreview: !_isInteractive,
            startDebounceOnImmediate: false);
    }

    private void AddMicroCellChunkKey(
        MicroCell cell,
        HashSet<RenderChunkKey> primaryChunks,
        HashSet<RenderChunkKey> dirtyChunks)
    {
        int microChunkSize = RenderChunkSize * 16;
        RenderChunkKey key = GetRenderChunkKey(cell);
        primaryChunks.Add(key);
        dirtyChunks.Add(key);

        int localX = FloorMod(cell.X, microChunkSize);
        int localY = FloorMod(cell.Y, microChunkSize);
        int localZ = FloorMod(cell.Z, microChunkSize);
        int minDx = localX == 0 ? -1 : 0;
        int maxDx = localX == microChunkSize - 1 ? 1 : 0;
        int minDy = localY == 0 ? -1 : 0;
        int maxDy = localY == microChunkSize - 1 ? 1 : 0;
        int minDz = localZ == 0 ? -1 : 0;
        int maxDz = localZ == microChunkSize - 1 ? 1 : 0;

        for (int ox = minDx; ox <= maxDx; ox++)
        for (int oy = minDy; oy <= maxDy; oy++)
        for (int oz = minDz; oz <= maxDz; oz++)
        {
            if (ox == 0 && oy == 0 && oz == 0) continue;
            dirtyChunks.Add(key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz });
        }
    }

    // Span edits record only chunks that actually received a changed voxel,
    // along with the exact face/edge/corner neighbors touched during the scan.
    // Light-source removals retain their wider one-chunk refresh requirement.
    private void RefreshChunksForDirtyChunkKeys(
        HashSet<RenderChunkKey> primaryChunks,
        HashSet<RenderChunkKey> dirtyChunks,
        HashSet<RenderChunkKey> lightSourceChunks)
    {
        foreach (RenderChunkKey key in lightSourceChunks)
        {
            for (int ox = -1; ox <= 1; ox++)
            for (int oy = -1; oy <= 1; oy++)
            for (int oz = -1; oz <= 1; oz++)
            {
                if (ox == 0 && oy == 0 && oz == 0) continue;
                dirtyChunks.Add(key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz });
            }
        }

        dirtyChunks.RemoveWhere(key => key.Y < 0 || key.Y * RenderChunkSize >= WorldHeight);
        RefreshDirtyChunkSet(
            dirtyChunks, primaryChunks.ToArray(), immediateBuild: true,
            updatePreview: !_isInteractive,
            startDebounceOnImmediate: false);
    }

    private void RefreshDirtyChunkSet(
        HashSet<RenderChunkKey> dirty,
        RenderChunkKey[] primaryChunks,
        bool immediateBuild,
        bool updatePreview,
        bool startDebounceOnImmediate)
    {
        if (dirty.Count == 0) return;

        _voxelRevision++;
        CancelConnectedPreviewRequest();
        _lastPreviewSignature = null;
        DateTime dirtyAt = DateTime.UtcNow;
        foreach (var key in dirty)
        {
            // Invalidate stale CPU results and cancel work that can no longer be
            // published. Each render chunk is visited exactly once per operation.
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
        if (updatePreview) UpdatePreview(_lastPreviewPoint);

        if (immediateBuild)
        {
            QueueEditedChunkBuilds(dirty, primaryChunks);
            UpdateChunkVisibility();
            if (startDebounceOnImmediate && !_chunkBuildDebounceTimer.IsEnabled)
                _chunkBuildDebounceTimer.Start();
        }
        else
        {
            UpdateChunkVisibility();
            _chunkBuildDebounceTimer.Stop();
            _chunkBuildDebounceTimer.Start();
        }
        OpenGlViewport?.InvalidateVisual();
    }

    private bool AccumulateCompressedMicroRegionChunkKeys(
        IEnumerable<MicroVoxelRegionBounds> bounds,
        HashSet<RenderChunkKey> primary,
        HashSet<RenderChunkKey> dirty)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(dirty);
        MicroVoxelRegionBounds[] regions = bounds.Distinct().ToArray();
        if (regions.Length == 0) return false;

        var affectedPrimary = new HashSet<RenderChunkKey>();

        bool ChunkIntersectsChangedBounds(RenderChunkKey key)
        {
            if (key.Y < 0 || (long)key.Y * RenderChunkSize >= WorldHeight)
                return false;
            MicroVoxelRegionBounds chunkBounds = GetMicroRenderChunkBounds(key);
            return regions.Any(region => region.TryIntersect(chunkBounds, out _));
        }

        // A descriptor may span millions of render chunks. Only already-known
        // chunks can have stale resident visuals/builds that need removal, so
        // intersect that bounded set directly instead of enumerating descriptor
        // volume.
        foreach (RenderChunkKey key in _chunkMeshesKnown)
            if (ChunkIntersectsChangedBounds(key))
                affectedPrimary.Add(key);

        // Newly-added descriptor content needs builds only inside the current
        // camera window. GetRenderableChunkKeys clips descriptor bounds before
        // enumeration and includes the same travel/retention margin as streaming.
        Point3D camera = GetBuildPriorityCameraPosition();
        int cameraChunkX = (int)Math.Floor(camera.X / RenderChunkSize);
        int cameraChunkY = (int)Math.Floor(camera.Y / RenderChunkSize);
        int cameraChunkZ = (int)Math.Floor(camera.Z / RenderChunkSize);
        const int prioritySortTravelMarginChunks = 4;
        int horizontalCandidateRadius = (int)Math.Min(int.MaxValue,
            Math.Abs((long)HorizontalRenderDistanceChunks) +
            MemoryBudget.RetentionBufferChunks + prioritySortTravelMarginChunks);
        int verticalCandidateRadius = (int)Math.Min(int.MaxValue,
            Math.Max(0L, VerticalRenderDistanceChunks) +
            MemoryBudget.RetentionBufferChunks + prioritySortTravelMarginChunks);
        foreach (RenderChunkKey key in GetRenderableChunkKeys(
            cameraChunkX, cameraChunkY, cameraChunkZ,
            horizontalCandidateRadius, verticalCandidateRadius))
            if (ChunkIntersectsChangedBounds(key))
                affectedPrimary.Add(key);

        if (affectedPrimary.Count == 0) return false;

        primary.UnionWith(affectedPrimary);
        dirty.UnionWith(affectedPrimary);

        // A compressed region touching a render-chunk face can change visibility
        // for regular or microvoxel content on the opposite side. Expand only
        // the touched face/edge/corner halo, not every neighbor of every chunk.
        foreach (RenderChunkKey key in affectedPrimary)
        {
            MicroVoxelRegionBounds chunk = GetMicroRenderChunkBounds(key);
            int minX = regions.Any(region => region.MinX <= chunk.MinX && region.MaxX >= chunk.MinX &&
                region.MinY <= chunk.MaxY && region.MaxY >= chunk.MinY &&
                region.MinZ <= chunk.MaxZ && region.MaxZ >= chunk.MinZ) ? -1 : 0;
            int maxX = regions.Any(region => region.MinX <= chunk.MaxX && region.MaxX >= chunk.MaxX &&
                region.MinY <= chunk.MaxY && region.MaxY >= chunk.MinY &&
                region.MinZ <= chunk.MaxZ && region.MaxZ >= chunk.MinZ) ? 1 : 0;
            int minY = regions.Any(region => region.MinY <= chunk.MinY && region.MaxY >= chunk.MinY &&
                region.MinX <= chunk.MaxX && region.MaxX >= chunk.MaxX &&
                region.MinZ <= chunk.MaxZ && region.MaxZ >= chunk.MinZ) ? -1 : 0;
            int maxY = regions.Any(region => region.MinY <= chunk.MaxY && region.MaxY >= chunk.MaxY &&
                region.MinX <= chunk.MaxX && region.MaxX >= chunk.MinX &&
                region.MinZ <= chunk.MaxZ && region.MaxZ >= chunk.MinZ) ? 1 : 0;
            int minZ = regions.Any(region => region.MinZ <= chunk.MinZ && region.MaxZ >= chunk.MinZ &&
                region.MinX <= chunk.MaxX && region.MaxX >= chunk.MinX &&
                region.MinY <= chunk.MaxY && region.MaxY >= chunk.MinY) ? -1 : 0;
            int maxZ = regions.Any(region => region.MinZ <= chunk.MaxZ && region.MaxZ >= chunk.MaxZ &&
                region.MinX <= chunk.MaxX && region.MaxX >= chunk.MinX &&
                region.MinY <= chunk.MaxY && region.MaxY >= chunk.MinY) ? 1 : 0;

            for (int ox = minX; ox <= maxX; ox++)
            for (int oy = minY; oy <= maxY; oy++)
            for (int oz = minZ; oz <= maxZ; oz++)
            {
                if (ox == 0 && oy == 0 && oz == 0) continue;
                RenderChunkKey neighbor = key with
                {
                    X = checked(key.X + ox),
                    Y = checked(key.Y + oy),
                    Z = checked(key.Z + oz)
                };
                if (neighbor.Y >= 0 && (long)neighbor.Y * RenderChunkSize < WorldHeight)
                    dirty.Add(neighbor);
            }
        }

        return true;
    }

    private void RefreshChunksForCompressedMicroRegions(
        IEnumerable<MicroVoxelRegionBounds> bounds,
        bool immediateBuild)
    {
        var primary = new HashSet<RenderChunkKey>();
        var dirty = new HashSet<RenderChunkKey>();
        if (!AccumulateCompressedMicroRegionChunkKeys(bounds, primary, dirty))
            return;

        _chunkManifestRevision++;
        RefreshDirtyChunkSet(
            dirty, primary.ToArray(),
            immediateBuild,
            updatePreview: !_isInteractive,
            startDebounceOnImmediate: false);
    }

    private void OnCompressedMicroVoxelRegionAdded(MicroVoxelRegionBounds bounds)
    {
        void RefreshAddedRegion() =>
            RefreshChunksForCompressedMicroRegions([bounds], immediateBuild: true);

        if (Dispatcher.CheckAccess())
            RefreshAddedRegion();
        else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshAddedRegion));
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
