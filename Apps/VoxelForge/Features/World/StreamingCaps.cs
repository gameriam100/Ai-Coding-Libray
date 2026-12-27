namespace VoxelForge.Native;

// The view distance limits that do not come from the RAM setting: a full graphics card, which
// gives the distance back as memory does, and a slow machine, which only delays what it hides.
public partial class MainWindow
{
    private readonly StreamingDistance _gpuDistance = new();
    private long _lastHiddenLoad;

    /// <summary>The renderer had to drop chunks.</summary>
    private void NoteGpuFull(int radius)
    {
        if (radius == int.MaxValue) return;
        _gpuDistance.Lowered(_streamingClock.Elapsed.TotalSeconds, radius);
    }

    /// <summary>Gives a ring back once it would fit in the graphics memory and the texture slots that are free now.</summary>
    /// <param name="loading">Chunks of the present radius are still on their way.</param>
    private void StepGpuViewCap(bool loading, int cameraChunkX, int cameraChunkY, int cameraChunkZ)
    {
        int cap = GpuViewCap.Radius;
        if (cap == int.MaxValue)
        {
            // Lifted elsewhere: another world or view distance.
            if (_gpuDistance.Cap != int.MaxValue) _gpuDistance.Reset();
            return;
        }
        // The render thread lowered it again and its notice is still on the way.
        if (cap != _gpuDistance.Cap || loading) return;

        int requested = Math.Clamp((int)Math.Round(_renderDistanceBlocks / RenderChunkSize),
            MinRenderDistanceChunks, MaxRenderDistanceChunks);
        long limit = MemoryBudget.GpuLimitBytes, used = MemoryBudget.GpuVertexUsedBytes;
        long free = GpuRoom.FreeBytes(limit, MemoryBudget.GpuBytes, MemoryBudget.GpuVertexCapacityBytes, used);
        int resident = MemoryBudget.GpuResidentChunks;
        (long All, long Full) Ring(int radius) =>
            NextRingChunks(radius, requested, cameraChunkX, cameraChunkY, cameraChunkZ);
        GpuSlots slots = MemoryBudget.GpuSlots;
        if (!GpuRoom.StepGrowth(_gpuDistance, _streamingClock.Elapsed.TotalSeconds, requested, limit, free,
                radius => GpuRoom.RingBytes(Ring(radius).All, used, resident, ChunkEstimateBytes),
                radius =>
                {
                    var (all, full) = Ring(radius);
                    return GpuRoom.SlotsFit(all, full, resident, slots, limit - MemoryBudget.GpuBytes,
                        GpuViewCap.Shortage, _gpuDistance.LastRaiseFailed);
                }) ||
            !GpuViewCap.Raise(cap, _gpuDistance.Cap))
            return;

        _shownGpuCap = _gpuDistance.Cap;
        // Only retry GPU-refused chunks after the cap has genuinely recovered.
        RetryRefusedChunks();
        HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
        VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
        _chunkBuildQueueDirty = true;
        UpdateChunkVisibility();
        RequestViewportRender();
    }

    /// <summary>
    /// A chunk the view does not reach just now is built only when nothing else is on its way,
    /// and at a slow pace: the machine is busy enough.
    /// </summary>
    private bool HasSpareTimeForHidden(int queued) =>
        queued == 0 && Volatile.Read(ref _activeChunkBuildJobs) == 0 && _renderBackend.PendingChunkUploadCount == 0 &&
        _streamingClock.ElapsedMilliseconds - _lastHiddenLoad >= StreamingPolicy.HiddenLoadMilliseconds;
}
