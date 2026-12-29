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
        if (!_openGlAvailable || _renderShutdown.IsCancellationRequested)
        {
            ChunkLifecycleRecorder.Record("result-discarded", (key.X, key.Y, key.Z), mesh.VertexCount, mesh.IndexCount,
                "renderer unavailable or shutting down");
            return;
        }
        if (!_chunkBuildVersions.IsCurrent(key, version))
        {
            ChunkLifecycleRecorder.Record("result-stale", (key.X, key.Y, key.Z), mesh.VertexCount, mesh.IndexCount,
                $"version={version}");
            return;
        }
        _chunkDirtySince.Remove(key);
        _chunkMeshesStale.Remove(key);
        SetChunkBytes(key, ChunkCost(mesh));
        ChunkLifecycleRecorder.Record("upload-queued", (key.X, key.Y, key.Z),
            mesh.VertexCount, mesh.IndexCount, $"empty={mesh.IsEmpty}; far={mesh.FarOnly}; version={version}");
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

    private bool HasUnbuiltChunks(Func<RenderChunkKey, bool> wanted)
    {
        foreach (var key in _cachedRenderChunkKeys)
        {
            if (!wanted(key)) continue;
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

    /// <summary>Collects the chunks with content around the camera; the sort follows on a worker.</summary>
    private void GatherChunkCandidates(int cameraChunkX, int cameraChunkY, int cameraChunkZ)
    {
        _lastChunkPrioritySortX = cameraChunkX;
        _lastChunkPrioritySortY = cameraChunkY;
        _lastChunkPrioritySortZ = cameraChunkZ;
        // Gathering is deferred until the camera has travelled four chunks. Include that
        // travel margin and the look-ahead around the live streaming radius.
        const int travelMarginChunks = 4;
        StreamingFocus focus = _streamingFocus;
        int lead = (int)Math.Ceiling(Math.Max(Math.Abs(focus.AheadX - focus.X), Math.Abs(focus.AheadZ - focus.Z)) /
            RenderChunkSize);
        int horizontalCandidateRadius = checked(
            (int)Math.Min(int.MaxValue,
                Math.Abs((long)HorizontalRenderDistanceChunks) +
                ChunkStreamingRetentionPolicy.EffectiveBuffer(_streamingRetentionEnabled, MemoryBudget.RetentionBufferChunks) +
                travelMarginChunks + lead));
        int verticalCandidateRadius = checked(
            (int)Math.Min(int.MaxValue,
                Math.Max(0L, VerticalRenderDistanceChunks) +
                ChunkStreamingRetentionPolicy.EffectiveBuffer(_streamingRetentionEnabled, MemoryBudget.RetentionBufferChunks) +
                travelMarginChunks));
        _gatheredChunkKeys = GetRenderableChunkKeys(
            cameraChunkX, cameraChunkY, cameraChunkZ,
            horizontalCandidateRadius, verticalCandidateRadius);
        RequestChunkPrioritySort();
    }

    // Loading keeps using the previous order until the new one is ready.
    private void RequestChunkPrioritySort()
    {
        if (_chunkPrioritySortPending)
        {
            _chunkPrioritySortRefreshPending = true;
            return;
        }
        _chunkPrioritySortRefreshPending = false;
        StreamingFocus focus = _streamingFocus;
        _sortedFocus = focus;
        RenderChunkKey[] gathered = _gatheredChunkKeys;
        int revision = ++_chunkPrioritySortRevision;
        _chunkPrioritySortPending = true;

        _ = Task.Run(() =>
        {
            var keys = new (double Priority, RenderChunkKey Key)[gathered.Length];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = (StreamingPolicy.Priority(gathered[i].X, gathered[i].Y, gathered[i].Z, focus), gathered[i]);
            Array.Sort(keys, static (left, right) =>
            {
                int comparison = left.Priority.CompareTo(right.Priority);
                if (comparison != 0) return comparison;
                comparison = left.Key.Y.CompareTo(right.Key.Y);
                if (comparison != 0) return comparison;
                comparison = left.Key.Z.CompareTo(right.Key.Z);
                return comparison != 0 ? comparison : left.Key.X.CompareTo(right.Key.X);
            });
            RenderChunkKey[] sorted = Array.ConvertAll(keys, entry => entry.Key);

            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (revision != _chunkPrioritySortRevision || _renderShutdown.IsCancellationRequested)
                        return;
                    _cachedRenderChunkKeys = sorted;
                    _chunkPrioritySortPending = false;
                    _chunkBuildQueueDirty = true;
                    if (_chunkPrioritySortRefreshPending)
                        RequestChunkPrioritySort();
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

        SyncBlockAtlas();
        if (!IsBlockAtlasReady)
        {
            _chunkBuildQueueDirty = true;
            _chunkStreamingTimer.Stop();
            return;
        }

        MemoryBudget.Sample();
        StreamingFocus focus = UpdateStreamingFocus();
        Point3D camera = GetBuildPriorityCameraPosition();
        int cameraChunkX = (int)Math.Floor(camera.X / RenderChunkSize);
        int cameraChunkY = (int)Math.Floor(camera.Y / RenderChunkSize);
        int cameraChunkZ = (int)Math.Floor(camera.Z / RenderChunkSize);
        int horizontalRadiusChunks = HorizontalRenderDistanceChunks;
        int verticalRadiusChunks = VerticalRenderDistanceChunks;
        int retentionBufferChunks = ChunkStreamingRetentionPolicy.EffectiveBuffer(
            _streamingRetentionEnabled, MemoryBudget.RetentionBufferChunks);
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
        bool gatherDue = _cachedRenderChunkKeys.Length == 0 ||
            manifestChanged || rangeChanged || force ||
            ChunkDistanceMath.GetSquaredDistance3D(sortDx, sortDy, sortDz) >= (UInt128)16;
        bool orderStale = _sortedFocus is null || SortIsStale(_sortedFocus, focus);
        UpdateChunkDetail(focus);

        // Streaming retention still updates at every 16-block boundary, but the
        // chunks are only gathered again after four chunks of travel or a world/range change.
        if (manifestChanged || cameraChunkChanged || rangeChanged || force)
        {
            _lastStreamCameraChunkX = cameraChunkX;
            _lastStreamCameraChunkY = cameraChunkY;
            _lastStreamCameraChunkZ = cameraChunkZ;
            _lastStreamRenderRadius = horizontalRadiusChunks;
            _lastStreamVerticalRenderRadius = verticalRadiusChunks;
            _lastStreamRetentionBufferChunks = retentionBufferChunks;
            _chunkBuildQueueDirty = true;
            if (gatherDue) GatherChunkCandidates(cameraChunkX, cameraChunkY, cameraChunkZ);
            else if (orderStale) RequestChunkPrioritySort();
        }
        else if (orderStale)
        {
            _chunkBuildQueueDirty = true;
            RequestChunkPrioritySort();
        }

        if (!manifestChanged && !cameraChunkChanged && !rangeChanged && !force &&
            (!_chunkBuildQueueDirty || _chunkStreamingTimer.IsEnabled))
            return;

        // Retain and prebuild one chunk ring beyond the visible radius. This prevents
        // chunks at the edge of the view from being evicted and rebuilt as the player
        // moves across chunk boundaries, while keeping residency bounded.
        // Chunks around the predicted position are loaded early, unless memory is short.
        int aheadChunkX = StreamingPolicy.Chunk(focus.AheadX), aheadChunkY = StreamingPolicy.Chunk(focus.AheadY),
            aheadChunkZ = StreamingPolicy.Chunk(focus.AheadZ);
        bool lookAhead = ChunkStreamingRetentionPolicy.ShouldLookAhead(
            _streamingRetentionEnabled,
            MemoryBudget.ViewRadiusCap == int.MaxValue,
            MemoryBudget.Pressure == MemoryPressure.Normal,
            aheadChunkX != cameraChunkX || aheadChunkY != cameraChunkY || aheadChunkZ != cameraChunkZ);
        bool Wanted(RenderChunkKey key) =>
            IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                streamHorizontalRadiusChunks, streamVerticalRadiusChunks) ||
            (lookAhead && IsChunkWithinRenderRange(key, aheadChunkX, aheadChunkY, aheadChunkZ,
                horizontalRadiusChunks, verticalRadiusChunks));
        // Finished chunks that leave the view are cached, not removed; coming back costs nothing.
        bool removedAny = false;
        _chunkMeshRemovalBuffer.Clear();
        foreach (var key in _chunkMeshesKnown)
        {
            if (Wanted(key)) _meshCache.Remove(CacheKey(key));
            else if (!_meshCache.Contains(CacheKey(key)) && !TryCacheChunk(key))
                _chunkMeshRemovalBuffer.Add(key);
        }
        foreach (var key in _chunkMeshesStale)
            if (!_chunkMeshesKnown.Contains(key) && !Wanted(key))
                _chunkMeshRemovalBuffer.Add(key);
        foreach (var key in _chunkMeshRemovalBuffer)
        {
            ChunkLifecycleRecorder.Record("stream-removed", (key.X, key.Y, key.Z), detail: "outside wanted range and not cached");
            RemoveChunkVisual(key, invalidateViewport: false);
            removedAny = true;
        }

        _urgentChunkRemovalBuffer.Clear();
        foreach (var key in _urgentChunkBuilds)
            if (!Wanted(key))
                _urgentChunkRemovalBuffer.Add(key);
        foreach (var key in _urgentChunkRemovalBuffer)
            _urgentChunkBuilds.Remove(key);
        removedAny |= TrimMeshCache();
        if (removedAny) RequestViewportRender();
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
        // Only what streaming can free counts against the setting. When the PC itself is
        // short of memory nothing more is taken: nearer chunks still replace farther ones.
        long used = _chunkBytesTotal + _renderBackend.PendingChunkUploadBytes;
        long budget = MemoryBudget.Pressure == MemoryPressure.Normal ? MemoryBudget.TotalLimitBytes : used;
        bool blocked = false, shortfall = MemoryBudget.Pressure == MemoryPressure.Critical ||
            used > budget + budget / 8;
        if (buildSlots > 0)
        {
            var admission = new StreamingAdmission<RenderChunkKey>(_cachedRenderChunkKeys, used, budget,
                ChunkEstimateBytes, key => AwaitsFullDetail(key) ? 0 : _chunkBytes.GetValueOrDefault(key),
                key => StreamingPolicy.IsNear(key.X - cameraChunkX, key.Y - cameraChunkY, key.Z - cameraChunkZ),
                key =>
                {
                    RemoveChunkVisual(key, invalidateViewport: false);
                    removedAny = true;
                });
            // QueueChunkBuild captures its immutable mesh snapshot synchronously on
            // the UI thread. Bound cumulative snapshot preparation per dispatcher
            // pass, so that with the last chunk and a collection it stays under 8 ms.
            const double snapshotPreparationBudgetMs = 4.0;
            long snapshotBudgetStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            long snapshotBudgetTicks = (long)(snapshotPreparationBudgetMs *
                System.Diagnostics.Stopwatch.Frequency / 1000.0);
            // A chunk that shows nothing is a hole; one waiting for full detail is already
            // represented by its far mesh. Fill holes first, except immediately beside the camera.
            _deferredUpgrades.Clear();
            bool drafting = HasManyHoles(Wanted);
            // Best chunk of those a slow machine does not draw just now.
            int hidden = -1;
            for (int i = 0; i < _cachedRenderChunkKeys.Length; i++)
            {
                if (queued > 0 &&
                    System.Diagnostics.Stopwatch.GetTimestamp() - snapshotBudgetStarted >= snapshotBudgetTicks)
                {
                    snapshotBudgetSpent = true;
                    break;
                }
                RenderChunkKey key = _cachedRenderChunkKeys[i];
                if (!Wanted(key)) continue;
                if (_chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key)) continue;
                bool beside = StreamingPolicy.IsBeside(
                    key.X - cameraChunkX, key.Y - cameraChunkY, key.Z - cameraChunkZ);
                if (!beside && StreamingPolicy.IsHidden(key.X, key.Z, focus))
                {
                    if (hidden < 0) hidden = i;
                    continue;
                }
                if (AwaitsFullDetail(key) && !beside)
                {
                    _deferredUpgrades.Add(i);
                    continue;
                }
                if (!admission.TryAdmit(i))
                {
                    // Chunks behind may stay out; a missing one in view shortens the distance.
                    blocked = true;
                    shortfall |= StreamingPolicy.Tier(key.X, key.Y, key.Z, focus) <= 1 &&
                        IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                            horizontalRadiusChunks, verticalRadiusChunks);
                    break;
                }
                QueueChunkBuild(key, bypassDebounce: true,
                    draft: drafting && !beside && !_chunkMeshesStale.Contains(key));
                queued++;
                if (queued >= buildSlots) break;
            }
            foreach (int i in _deferredUpgrades)
            {
                if (queued >= buildSlots || snapshotBudgetSpent) break;
                if (queued > 0 &&
                    System.Diagnostics.Stopwatch.GetTimestamp() - snapshotBudgetStarted >= snapshotBudgetTicks)
                {
                    snapshotBudgetSpent = true;
                    break;
                }
                if (!admission.TryAdmit(i)) break;
                QueueChunkBuild(_cachedRenderChunkKeys[i], bypassDebounce: true);
                queued++;
            }
            // Never counts as a shortfall: nothing that is on screen is missing.
            if (hidden >= 0 && HasSpareTimeForHidden(queued) && admission.TryAdmit(hidden))
            {
                QueueChunkBuild(_cachedRenderChunkKeys[hidden], bypassDebounce: true);
                _lastHiddenLoad = _streamingClock.ElapsedMilliseconds;
                queued++;
            }
            used = admission.Used;
            if (admission.Evicted > 0) RequestViewportRender();
        }

        bool hasMoreInRange = !blocked && HasUnbuiltChunks(Wanted);
        bool hasUrgentInRange = _urgentChunkBuilds.Any(Wanted);
        _chunkBuildQueueDirty = hasMoreInRange || hasUrgentInRange;
        if (snapshotBudgetSpent) ContinueChunkStreaming();
        else if (_chunkBuildQueueDirty) ScheduleChunkStreaming();
        else
        {
            _chunkStreamingTimer.Stop();
            if (activeBuilds == 0 && queued == 0)
            {
                _cpuWorkerScheduler.NoteIdle();
            }
        }
        SetStreamingRecheck(blocked || MemoryBudget.ViewRadiusCap != int.MaxValue);
        // The caps grow only once all inside them is loaded (that includes what a slow
        // machine leaves out for now): before that, "used" says nothing about what fits.
        bool loading = hasMoreInRange || queued > 0 || activeBuilds > 0 || pendingUploads > 0;
        StepStreamingDistance(shortfall, loading ? budget : used, budget,
            cameraChunkX, cameraChunkY, cameraChunkZ);
        StepGpuViewCap(loading, cameraChunkX, cameraChunkY, cameraChunkZ);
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
