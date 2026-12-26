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
    private void ApplyChunkBuildResult(RenderChunkKey key, long version, IndexedChunkMesh mesh)
    {
        if (!_openGlAvailable || _renderShutdown.IsCancellationRequested || !_chunkBuildVersions.IsCurrent(key, version)) return;
        _chunkDirtySince.Remove(key);
        _chunkMeshesStale.Remove(key);
        _renderBackend.SetChunkMesh(key.X, key.Y, key.Z, mesh);
        RequestViewportRender();
    }

    private bool IsChunkWithinRenderRange(RenderChunkKey key, int cameraChunkX, int cameraChunkY, int cameraChunkZ,
        int horizontalRadiusChunks, int verticalRadiusChunks)
    {
        long dx = (long)key.X - cameraChunkX;
        long dy = (long)key.Y - cameraChunkY;
        long dz = (long)key.Z - cameraChunkZ;
        return ChunkVisibilityCandidateFilter.IsWithinRenderRange(
            dx, dy, dz, horizontalRadiusChunks, verticalRadiusChunks);
    }

    private bool HasUnbuiltChunksInRenderRange(int cameraChunkX, int cameraChunkY, int cameraChunkZ,
        int horizontalRadiusChunks, int verticalRadiusChunks)
    {
        foreach (var key in _cachedRenderChunkKeys)
        {
            if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                horizontalRadiusChunks, verticalRadiusChunks)) continue;
            if (_chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key)) continue;
            return true;
        }
        return false;
    }

    private void ScheduleChunkStreaming()
    {
        if (!_openGlAvailable || !_renderChunksEnabled || _renderShutdown.IsCancellationRequested || !_chunkBuildQueueDirty) return;
        EnsureWorkerSchedulerSampling();
        if (!_chunkStreamingTimer.IsEnabled) _chunkStreamingTimer.Start();
    }

    private void RequestChunkPrioritySort(int cameraChunkX, int cameraChunkY, int cameraChunkZ)
    {
        _lastChunkPrioritySortX = cameraChunkX;
        _lastChunkPrioritySortY = cameraChunkY;
        _lastChunkPrioritySortZ = cameraChunkZ;
        _chunkPrioritySortRefreshPending = false;
        // Priority sorting is deferred until the camera has travelled four
        // chunks. Include that travel margin around the live streaming radius so
        // nearby candidates cannot fall out of the cached list before the next sort.
        const int prioritySortTravelMarginChunks = 4;
        int horizontalCandidateRadius = checked(
            (int)Math.Min(int.MaxValue,
                Math.Abs((long)HorizontalRenderDistanceChunks) +
                MemoryBudget.RetentionBufferChunks +
                prioritySortTravelMarginChunks));
        int verticalCandidateRadius = checked(
            (int)Math.Min(int.MaxValue,
                Math.Max(0L, VerticalRenderDistanceChunks) +
                MemoryBudget.RetentionBufferChunks +
                prioritySortTravelMarginChunks));
        RenderChunkKey[] keys = GetRenderableChunkKeys(
            cameraChunkX, cameraChunkY, cameraChunkZ,
            horizontalCandidateRadius, verticalCandidateRadius);
        int revision = ++_chunkPrioritySortRevision;
        _chunkPrioritySortPending = true;
        _chunkStreamingTimer.Stop();

        _ = Task.Run(() =>
        {
            Array.Sort(keys, (left, right) =>
            {
                long leftX = (long)left.X - cameraChunkX;
                long leftY = (long)left.Y - cameraChunkY;
                long leftZ = (long)left.Z - cameraChunkZ;
                long rightX = (long)right.X - cameraChunkX;
                long rightY = (long)right.Y - cameraChunkY;
                long rightZ = (long)right.Z - cameraChunkZ;
                UInt128 leftDistance = ChunkDistanceMath.GetSquaredDistance3D(leftX, leftY, leftZ);
                UInt128 rightDistance = ChunkDistanceMath.GetSquaredDistance3D(rightX, rightY, rightZ);
                int comparison = leftDistance.CompareTo(rightDistance);
                if (comparison != 0) return comparison;
                comparison = left.Y.CompareTo(right.Y);
                if (comparison != 0) return comparison;
                comparison = left.Z.CompareTo(right.Z);
                return comparison != 0 ? comparison : left.X.CompareTo(right.X);
            });

            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (revision != _chunkPrioritySortRevision || _renderShutdown.IsCancellationRequested)
                        return;
                    _cachedRenderChunkKeys = keys;
                    _chunkPrioritySortPending = false;
                    _chunkBuildQueueDirty = true;
                    if (_chunkPrioritySortRefreshPending)
                    {
                        _chunkPrioritySortRefreshPending = false;
                        Point3D latestCamera = GetBuildPriorityCameraPosition();
                        RequestChunkPrioritySort(
                            (int)Math.Floor(latestCamera.X / RenderChunkSize),
                            (int)Math.Floor(latestCamera.Y / RenderChunkSize),
                            (int)Math.Floor(latestCamera.Z / RenderChunkSize));
                        return;
                    }
                    UpdateChunkVisibility();
                }));
            }
            catch (InvalidOperationException) { }
        });
    }

    private void UpdateChunkVisibility(bool force = false)
    {
        if (!_openGlAvailable || _renderShutdown.IsCancellationRequested ||
            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        // Camera motion can cross chunk boundaries inside the OpenGL render callback.
        // Defer the world/index scans and queue maintenance to a coalesced Background
        // dispatcher task so the current frame can finish without streaming work inline.
        if (force)
            Interlocked.Exchange(ref _chunkVisibilityForcePending, 1);
        if (Interlocked.Exchange(ref _chunkVisibilityUpdatePending, 1) != 0)
            return;

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref _chunkVisibilityUpdatePending, 0);
                bool forceUpdate = Interlocked.Exchange(ref _chunkVisibilityForcePending, 0) != 0;
                if (!_openGlAvailable || _renderShutdown.IsCancellationRequested)
                    return;

                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try { UpdateChunkVisibilityCore(forceUpdate); }
                finally
                {
                    _performancePhases.RecordChunkVisibility(
                        (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _chunkVisibilityUpdatePending, 0);
            Interlocked.Exchange(ref _chunkVisibilityForcePending, 0);
        }
    }

    private int WorkerSlotLimit => Math.Min(_cpuWorkerScheduler.CurrentLimit, MemoryBudget.MaxMeshWorkers);

    private void UpdateChunkVisibilityCore(bool force)
    {
        if (!_renderChunksEnabled)
        {
            _chunkStreamingTimer.Stop();
            _chunkBuildQueueDirty = true;
            return;
        }

        MemoryBudget.Sample();
        Point3D camera = GetBuildPriorityCameraPosition();
        int cameraChunkX = (int)Math.Floor(camera.X / RenderChunkSize);
        int cameraChunkY = (int)Math.Floor(camera.Y / RenderChunkSize);
        int cameraChunkZ = (int)Math.Floor(camera.Z / RenderChunkSize);
        int horizontalRadiusChunks = HorizontalRenderDistanceChunks;
        int verticalRadiusChunks = VerticalRenderDistanceChunks;
        int retentionBufferChunks = MemoryBudget.RetentionBufferChunks;
        int streamHorizontalRadiusChunks = horizontalRadiusChunks + retentionBufferChunks;
        int streamVerticalRadiusChunks = verticalRadiusChunks + retentionBufferChunks;
        bool manifestChanged = _publishedChunkManifestRevision != _chunkManifestRevision;
        bool cameraChunkChanged = cameraChunkX != _lastStreamCameraChunkX ||
            cameraChunkY != _lastStreamCameraChunkY || cameraChunkZ != _lastStreamCameraChunkZ;
        bool retentionChanged = retentionBufferChunks != _lastStreamRetentionBufferChunks;
        bool rangeChanged = horizontalRadiusChunks != _lastStreamRenderRadius ||
            verticalRadiusChunks != _lastStreamVerticalRenderRadius ||
            retentionChanged;

        if (manifestChanged)
            _publishedChunkManifestRevision = _chunkManifestRevision;

        long sortDx = (long)cameraChunkX - _lastChunkPrioritySortX;
        long sortDy = (long)cameraChunkY - _lastChunkPrioritySortY;
        long sortDz = (long)cameraChunkZ - _lastChunkPrioritySortZ;
        bool prioritySortDue = _cachedRenderChunkKeys.Length == 0 ||
            manifestChanged || rangeChanged || force ||
            ChunkDistanceMath.GetSquaredDistance3D(sortDx, sortDy, sortDz) >= (UInt128)16;

        // Streaming retention still updates at every 16-block boundary, but the
        // full all-chunk priority sort only refreshes after four chunks of travel
        // or a world/range change.
        if (manifestChanged || cameraChunkChanged || rangeChanged || force)
        {
            _lastStreamCameraChunkX = cameraChunkX;
            _lastStreamCameraChunkY = cameraChunkY;
            _lastStreamCameraChunkZ = cameraChunkZ;
            _lastStreamRenderRadius = horizontalRadiusChunks;
            _lastStreamVerticalRenderRadius = verticalRadiusChunks;
            _lastStreamRetentionBufferChunks = retentionBufferChunks;
            _chunkBuildQueueDirty = true;
            if (prioritySortDue)
            {
                if (_chunkPrioritySortPending)
                    _chunkPrioritySortRefreshPending = true;
                else
                    RequestChunkPrioritySort(cameraChunkX, cameraChunkY, cameraChunkZ);
            }
        }

        if (_chunkPrioritySortPending) return;

        if (!manifestChanged && !cameraChunkChanged && !rangeChanged && !force &&
            (!_chunkBuildQueueDirty || _chunkStreamingTimer.IsEnabled))
            return;

        // Retain and prebuild one chunk ring beyond the visible radius. This prevents
        // chunks at the edge of the view from being evicted and rebuilt as the player
        // moves across chunk boundaries, while keeping residency bounded.
        bool removedAny = false;
        _chunkMeshRemovalBuffer.Clear();
        foreach (var key in _chunkMeshesKnown)
            if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                streamHorizontalRadiusChunks, streamVerticalRadiusChunks))
                _chunkMeshRemovalBuffer.Add(key);
        foreach (var key in _chunkMeshesStale)
            if (!_chunkMeshesKnown.Contains(key) && !IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY,
                cameraChunkZ, streamHorizontalRadiusChunks, streamVerticalRadiusChunks))
                _chunkMeshRemovalBuffer.Add(key);
        foreach (var key in _chunkMeshRemovalBuffer)
        {
            RemoveChunkVisual(key, invalidateViewport: false);
            removedAny = true;
        }

        _urgentChunkRemovalBuffer.Clear();
        foreach (var key in _urgentChunkBuilds)
            if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                streamHorizontalRadiusChunks, streamVerticalRadiusChunks))
                _urgentChunkRemovalBuffer.Add(key);
        foreach (var key in _urgentChunkRemovalBuffer)
            _urgentChunkBuilds.Remove(key);
        if (removedAny) OpenGlViewport?.InvalidateVisual();
        // Only after a change that can free room, so standing still never rebuilds.
        if (removedAny || cameraChunkChanged || rangeChanged) RetryRefusedChunks();

        // A chunk is considered in-flight until both CPU meshing and its GPU upload
        // are complete. This hard cap prevents an unbounded queue of completed meshes
        // from accumulating while the renderer is catching up.
        int activeBuilds = Volatile.Read(ref _activeChunkBuildJobs);
        int pendingUploads = _renderBackend.PendingChunkUploadCount;
        int outstanding = Math.Max(_chunkBuildCancellations.Count, activeBuilds) + pendingUploads;
        int cpuSlots = Math.Max(0, WorkerSlotLimit - activeBuilds);
        int pipelineSlots = Math.Max(0, MemoryBudget.MaxLoadsInFlight - outstanding);
        int buildSlots = Math.Min(cpuSlots, pipelineSlots);
        int queued = 0;
        bool snapshotBudgetSpent = false;
        if (buildSlots > 0)
        {
            // QueueChunkBuild captures its immutable mesh snapshot synchronously on
            // the UI thread. Bound cumulative snapshot preparation per dispatcher
            // pass so several expensive chunks cannot monopolize one frame.
            const double snapshotPreparationBudgetMs = 6.0;
            long snapshotBudgetStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            long snapshotBudgetTicks = (long)(snapshotPreparationBudgetMs *
                System.Diagnostics.Stopwatch.Frequency / 1000.0);
            foreach (var key in _cachedRenderChunkKeys)
            {
                if (queued > 0 &&
                    System.Diagnostics.Stopwatch.GetTimestamp() - snapshotBudgetStarted >= snapshotBudgetTicks)
                {
                    snapshotBudgetSpent = true;
                    break;
                }
                if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                    streamHorizontalRadiusChunks, streamVerticalRadiusChunks)) continue;
                if (_chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key)) continue;
                if (!MemoryBudget.CanAdmitChunk()) break;
                QueueChunkBuild(key, bypassDebounce: true);
                queued++;
                if (queued >= buildSlots) break;
            }
        }

        bool hasMoreInRange = HasUnbuiltChunksInRenderRange(cameraChunkX, cameraChunkY, cameraChunkZ,
            streamHorizontalRadiusChunks, streamVerticalRadiusChunks);
        bool hasUrgentInRange = _urgentChunkBuilds.Any(key => IsChunkWithinRenderRange(key,
            cameraChunkX, cameraChunkY, cameraChunkZ, streamHorizontalRadiusChunks, streamVerticalRadiusChunks));
        _chunkBuildQueueDirty = hasMoreInRange || hasUrgentInRange;
        if (snapshotBudgetSpent) ContinueChunkStreaming();
        else if (_chunkBuildQueueDirty) ScheduleChunkStreaming();
        else _chunkStreamingTimer.Stop();
    }

    /// <summary>
    /// Refills free worker slots without waiting for the timer. The pass is posted
    /// at Background priority, so input and drawing still run between passes.
    /// </summary>
    private void ContinueChunkStreaming()
    {
        _chunkStreamingTimer.Stop();
        UpdateChunkVisibility();
    }

    private void CreateStarterBuild()
    {
        var grass = FindBlock("grass_block");
        var stone = FindBlock("stone");
        var white = FindBlock("white_wool");
        var red = FindBlock("red_wool");
        var cyan = FindBlock("cyan_concrete");
        for (int x = 5; x <= 10; x++)
            for (int z = 5; z <= 10; z++) _voxels[new Cell(x, 0, z)] = grass;
        for (int x = 6; x <= 9; x++)
            for (int z = 6; z <= 9; z++) _voxels[new Cell(x, 1, z)] = stone;
        for (int y = 2; y <= 3; y++)
        {
            _voxels[new Cell(6, y, 6)] = white;
            _voxels[new Cell(9, y, 6)] = white;
            _voxels[new Cell(6, y, 9)] = white;
            _voxels[new Cell(9, y, 9)] = white;
            _voxels[new Cell(7, y, 6)] = cyan;
            _voxels[new Cell(8, y, 6)] = cyan;
        }
        for (int x = 6; x <= 9; x++)
            for (int z = 6; z <= 9; z++) _voxels[new Cell(x, 4, z)] = red;
    }

    private BlockDefinition FindBlock(string id) => _blocks.First(b => b.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

}
