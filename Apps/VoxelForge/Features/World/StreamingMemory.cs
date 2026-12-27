using System.Numerics;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

// What streaming holds in memory, where it looks, and the view distance memory allows.
public partial class MainWindow
{
    private const long UnknownChunkBytes = 128 * 1024, SmallestChunkEstimate = 32 * 1024;
    // CPU bytes and GPU bytes of every loaded or building chunk: what unloading gives back.
    private readonly Dictionary<RenderChunkKey, long> _chunkBytes = new();
    private long _chunkBytesTotal;
    // Out of view, meshes kept; their bytes are part of _chunkBytes like any other chunk's.
    private readonly ChunkMeshCache<(int X, int Y, int Z)> _meshCache = new();
    private readonly StreamingDistance _streamingDistance = new();
    private readonly MotionPredictor _motion = new();
    private readonly System.Diagnostics.Stopwatch _streamingClock = System.Diagnostics.Stopwatch.StartNew();
    private StreamingFocus _streamingFocus = new(0, 0, 0, 0, 0, 0, 0, 0);
    private StreamingFocus? _sortedFocus;
    private DispatcherTimer? _streamingRecheckTimer;
    private int _shownMemoryRadius = int.MaxValue;

    private long ChunkEstimateBytes => _chunkBytes.Count == 0
        ? UnknownChunkBytes
        : Math.Max(SmallestChunkEstimate, _chunkBytesTotal / _chunkBytes.Count);

    private void SetChunkBytes(RenderChunkKey key, long bytes)
    {
        if (_chunkBytes.Remove(key, out long previous)) _chunkBytesTotal -= previous;
        if (bytes <= 0) return;
        _chunkBytes[key] = bytes;
        _chunkBytesTotal += bytes;
    }

    /// <summary>Holds room for a chunk while its snapshot and mesh are being built.</summary>
    private void ReserveChunkBytes(RenderChunkKey key)
    {
        if (!_chunkBytes.ContainsKey(key)) SetChunkBytes(key, ChunkEstimateBytes);
    }

    private static long ChunkCost(IndexedChunkMesh mesh)
    {
        long bytes = 0;
        // Vertex ranges are handed out in powers of two.
        if (mesh.VertexCount > 0)
            bytes = (long)BitOperations.RoundUpToPowerOf2((ulong)mesh.VertexCount * PackedVoxelVertexBuilder.Stride);
        if (mesh.Light is not null) bytes += mesh.Light.Length;
        if (mesh.Ray is { } ray)
        {
            bytes += RayChunkVolume.CellCount * 4L * 2; // cells on the GPU and kept here
            foreach (RayShapeData shape in ray.Shapes)
                bytes += shape.HasMaterials ? 512 + RayShapeData.VoxelCount * 2 : 512;
        }
        if (mesh.Far is { } far)
            bytes += (far.Cells is null ? 0 : far.Cells.Length * 2L) + far.Boxes.Length * 16L;
        return bytes;
    }

    private static (int X, int Y, int Z) CacheKey(RenderChunkKey key) => (key.X, key.Y, key.Z);

    /// <summary>A chunk left the view: keep it if it is finished, else drop it.</summary>
    private bool TryCacheChunk(RenderChunkKey key)
    {
        if (!_chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key) ||
            _chunkMeshesRefused.Contains(key) || _chunkDirtySince.ContainsKey(key)) return false;
        _meshCache.Add(CacheKey(key), _chunkBytes.GetValueOrDefault(key));
        return true;
    }

    /// <summary>Drops the oldest cached chunks until the cache fits what is left of the budgets.</summary>
    private bool TrimMeshCache()
    {
        long cached = _meshCache.Bytes;
        long wanted = _chunkBytesTotal - cached + _renderBackend.PendingChunkUploadBytes +
            MemoryBudget.MaxLoadsInFlight * ChunkEstimateBytes;
        // The 2D view draws all that is loaded, so it keeps nothing for later.
        long allowed = _twoDMode && !_isInteractive ? 0 : ChunkCacheBudget.Bytes(MemoryBudget.TotalLimitBytes, MemoryBudget.GpuLimitBytes,
            MemoryBudget.GpuBytes, wanted,
            MemoryBudget.Pressure != MemoryPressure.Normal || MemoryBudget.ViewRadiusCap != int.MaxValue);
        bool removed = false;
        while (_meshCache.TryTakeOldest(allowed, out var key))
        {
            RemoveChunkVisual(new RenderChunkKey(key.X, key.Y, key.Z), invalidateViewport: false);
            removed = true;
        }
        return removed;
    }

    /// <summary>A changed chunk that is only cached is forgotten instead of rebuilt.</summary>
    private void DropCachedChunks(HashSet<RenderChunkKey> changed)
    {
        if (_meshCache.Count == 0) return;
        changed.RemoveWhere(key =>
        {
            if (!_meshCache.Contains(CacheKey(key))) return false;
            RemoveChunkVisual(key, invalidateViewport: false);
            return true;
        });
    }

    private void ClearMeshCache()
    {
        foreach (var key in _meshCache.Keys())
            RemoveChunkVisual(new RenderChunkKey(key.X, key.Y, key.Z), invalidateViewport: false);
    }

    private StreamingFocus UpdateStreamingFocus()
    {
        Point3D camera = GetBuildPriorityCameraPosition();
        double now = _streamingClock.Elapsed.TotalSeconds;
        _motion.Sample(now, camera.X, camera.Y, camera.Z);
        var ahead = _motion.Predict(now, camera.X, camera.Y, camera.Z);
        // Only a level first-person view has a front; an orbit camera sees all sides.
        bool sided = _isInteractive && Math.Abs(_pitch) < 1.2;
        _streamingFocus = new StreamingFocus(camera.X, camera.Y, camera.Z, ahead.X, ahead.Y, ahead.Z,
            sided ? -Math.Sin(_yaw) : 0, sided ? -Math.Cos(_yaw) : 0, _meshCache.Contains, DrawnDistance.Blocks, _renderDistanceBlocks, VerticalRenderDistanceChunks);
        StreamingFocus.Current = _streamingFocus;
        return _streamingFocus;
    }

    /// <summary>True when the view turned or the path ahead moved on since the chunks were sorted.</summary>
    private bool NoteStreamingMotion()
    {
        StreamingFocus focus = UpdateStreamingFocus();
        return _sortedFocus is not { } sorted || SortIsStale(sorted, focus);
    }

    private static bool SortIsStale(StreamingFocus sorted, StreamingFocus now)
    {
        bool hadSide = sorted.ForwardX != 0 || sorted.ForwardZ != 0, hasSide = now.ForwardX != 0 || now.ForwardZ != 0;
        if (hadSide != hasSide) return true;
        // The cut view distance moved by a chunk or more.
        if (Math.Abs(sorted.DrawnBlocks - now.DrawnBlocks) >= RenderChunkSize) return true;
        // Turned more than 30 degrees.
        if (hasSide && sorted.ForwardX * now.ForwardX + sorted.ForwardZ * now.ForwardZ < 0.866) return true;
        static (int, int, int) Chunk(double x, double y, double z) =>
            (StreamingPolicy.Chunk(x), StreamingPolicy.Chunk(y), StreamingPolicy.Chunk(z));
        return Chunk(sorted.X, sorted.Y, sorted.Z) != Chunk(now.X, now.Y, now.Z) ||
            Chunk(sorted.AheadX, sorted.AheadY, sorted.AheadZ) != Chunk(now.AheadX, now.AheadY, now.AheadZ);
    }

    /// <summary>
    /// The chunks the next step of a view capped at <paramref name="radius"/> would add, and how many of them
    /// would be built in full. At the requested distance that step lifts the cap: the whole vertical distance
    /// and the ring kept beyond the view come with it.
    /// </summary>
    private (long All, long Full) NextRingChunks(int radius, int requested,
        int cameraChunkX, int cameraChunkY, int cameraChunkZ)
    {
        long all = 0, full = 0;
        bool lift = radius >= requested;
        int vertical = Math.Max(MinRenderDistanceChunks, Math.Min(radius, _verticalRenderDistanceChunks));
        int nextVertical = lift ? _verticalRenderDistanceChunks + 1
            : Math.Max(MinRenderDistanceChunks, Math.Min(radius + 1, _verticalRenderDistanceChunks));
        foreach (RenderChunkKey key in _cachedRenderChunkKeys)
            if (!_chunkMeshesKnown.Contains(key) &&
                IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ, radius + 1, nextVertical) &&
                !IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ, radius, vertical))
            {
                all++;
                if (!IsFarOnlyNow(key)) full++;
            }
        return (all, full);
    }

    /// <summary>Another world: the old one's memory limit and growth wait do not count.</summary>
    private void ResetStreamingDistance()
    {
        _streamingDistance.Reset();
        MemoryBudget.MemoryRadiusCap = _shownMemoryRadius = int.MaxValue;
        HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
        VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
    }

    private void StepStreamingDistance(bool shortfall, long used, long budget,
        int cameraChunkX, int cameraChunkY, int cameraChunkZ)
    {
        int requested = Math.Min(MemoryBudget.GpuRadiusCap, Math.Clamp(
            (int)Math.Round(_renderDistanceBlocks / RenderChunkSize), MinRenderDistanceChunks, MaxRenderDistanceChunks));
        // An empty world (cleared or replaced) starts over at the full distance.
        if (_chunkBytes.Count == 0 && !shortfall) _streamingDistance.Reset();
        _streamingDistance.Step(_streamingClock.Elapsed.TotalSeconds, requested, shortfall, used, budget,
            radius => NextRingChunks(radius, requested, cameraChunkX, cameraChunkY, cameraChunkZ).All *
                ChunkEstimateBytes);
        if (_streamingDistance.Cap == MemoryBudget.MemoryRadiusCap) return;

        MemoryBudget.MemoryRadiusCap = _streamingDistance.Cap;
        HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
        VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
        if (_streamingDistance.Cap < _shownMemoryRadius)
            ShowStatus($"\u26A0 Memory: {HorizontalRenderDistanceChunks} chunks");
        _shownMemoryRadius = _streamingDistance.Cap;
        _chunkBuildQueueDirty = true;
        UpdateChunkVisibility();
        RequestViewportRender();
    }

    private const double HeapTrimIntervalSeconds = 30;
    private DispatcherTimer? _heapTrimTimer;
    private (Point3D Camera, double Yaw, double Pitch) _heapTrimPose;
    private double _lastHeapTrim = double.NegativeInfinity;

    /// <summary>Streaming is done: once the view has rested, hand unused heap memory back.</summary>
    private void ScheduleHeapTrim()
    {
        if (_heapTrimTimer is null)
        {
            _heapTrimTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            _heapTrimTimer.Tick += (_, _) => TrimHeapWhenResting();
        }
        if (_heapTrimTimer.IsEnabled) return;
        _heapTrimPose = (GetBuildPriorityCameraPosition(), _yaw, _pitch);
        _heapTrimTimer.Start();
    }

    private void TrimHeapWhenResting()
    {
        var pose = (GetBuildPriorityCameraPosition(), _yaw, _pitch);
        bool resting = pose == _heapTrimPose && !_chunkBuildQueueDirty &&
            Volatile.Read(ref _activeChunkBuildJobs) == 0 && _renderBackend.PendingChunkUploadCount == 0 &&
            _streamingClock.Elapsed.TotalSeconds - _lastHeapTrim >= HeapTrimIntervalSeconds;
        _heapTrimPose = pose;
        if (_renderShutdown.IsCancellationRequested) _heapTrimTimer!.Stop();
        else if (resting)
        {
            _heapTrimTimer!.Stop();
            GCMemoryInfo heap = GC.GetGCMemoryInfo();
            if (!HeapTrim.IsWorthIt(heap.TotalCommittedBytes, heap.HeapSizeBytes - heap.FragmentedBytes))
                return;
            _lastHeapTrim = _streamingClock.Elapsed.TotalSeconds;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }

    /// <summary>While memory limits streaming, look again although nothing moves.</summary>
    private void SetStreamingRecheck(bool needed)
    {
        if (!needed)
        {
            _streamingRecheckTimer?.Stop();
            return;
        }
        if (_streamingRecheckTimer is null)
        {
            _streamingRecheckTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _streamingRecheckTimer.Tick += (_, _) =>
            {
                if (_renderShutdown.IsCancellationRequested) { _streamingRecheckTimer.Stop(); return; }
                _chunkBuildQueueDirty = true;
                UpdateChunkVisibility();
            };
        }
        if (!_streamingRecheckTimer.IsEnabled) _streamingRecheckTimer.Start();
    }
}
