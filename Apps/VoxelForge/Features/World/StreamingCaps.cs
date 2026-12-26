namespace VoxelForge.Native;

// The view distance limits that do not come from the RAM setting: a full graphics card, which
// gives the distance back as memory does, and a slow machine, which only delays what it hides.
public partial class MainWindow
{
    private readonly StreamingDistance _gpuDistance = new();
    // What the loaded chunks held when the graphics memory was last full.
    private long _gpuFullBytes;
    private long _lastHiddenLoad;

    /// <summary>The renderer had to drop chunks: what is loaded now is what fits.</summary>
    private void NoteGpuFull(int radius)
    {
        if (radius == int.MaxValue) return;
        _gpuDistance.Lowered(_streamingClock.Elapsed.TotalSeconds, radius);
        _gpuFullBytes = _chunkBytesTotal - _renderBackend.PendingChunkUploadBytes;
    }

    /// <summary>Gives a ring back once it would fit beside what is loaded now.</summary>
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
        if (!_gpuDistance.Step(_streamingClock.Elapsed.TotalSeconds, requested, false, _chunkBytesTotal, _gpuFullBytes,
                radius => NextRingBytes(radius, cameraChunkX, cameraChunkY, cameraChunkZ)) ||
            !GpuViewCap.Raise(cap, _gpuDistance.Cap))
            return;

        _shownGpuCap = _gpuDistance.Cap;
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
