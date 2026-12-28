using System.Threading;

namespace VoxelForge.Native;

/// <summary>
/// Owns the boundary between UI-produced render state and API-specific rendering.
/// The native OpenTK render thread is the sole owner of the OpenGL context.
/// </summary>
internal sealed class RenderBackendCoordinator
{
    private readonly IVoxelRenderBackend _backend;
    private readonly RenderFrameMailbox _mailbox = new();
    private long _lastConsumedSequence;
    private RenderFrameSnapshot _lastSnapshot;
    private bool _hasLastSnapshot;
    private int _invalidated;
    private int _contextOwnerThreadId;
    private int _renderCalls;
    private long _lastSnapshotAgeMicroseconds;
    private int _graphicsShutdownRequested;
    private int _graphicsReleaseState;

    public RenderBackendCoordinator(IVoxelRenderBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _backend.Invalidated += Invalidate;
        _backend.RenderWorkReady += Invalidate;
    }

    /// <summary>Raised from any thread when the render thread should look for work.</summary>
    public event Action? Woken;

    /// <summary>Something outside the snapshot changed what a frame would show.</summary>
    public void Invalidate()
    {
        Interlocked.Exchange(ref _invalidated, 1);
        Woken?.Invoke();
    }

    public bool ConsumeInvalidation() => Interlocked.Exchange(ref _invalidated, 0) != 0;

    public int ContextOwnerThreadId => Volatile.Read(ref _contextOwnerThreadId);
    public int RenderCalls => Volatile.Read(ref _renderCalls);
    public long LastSnapshotAgeMicroseconds => Interlocked.Read(ref _lastSnapshotAgeMicroseconds);
    public RenderFrameMetrics LastFrameMetrics => _backend.LastFrameMetrics;
    public int RayVoxelGpuChunkCount => _backend.RayVoxelGpuChunkCount;
    public int RayVoxelGpuShapeCount => _backend.RayVoxelGpuShapeCount;
    public long RayVoxelGpuTextureBytes => _backend.RayVoxelGpuTextureBytes;
    public bool IsInitializationPending => _backend.IsInitializationPending;
    public int PendingChunkUploadCount => _backend.PendingChunkUploadCount;
    public bool HasLiveParticles => _backend.HasLiveParticles;
    public double SkySpeed => _backend.GetSkyTimeSpeed() ?? 0;
    public bool HasPendingUploads => _backend.HasPendingUploads;
    public long PendingChunkUploadBytes => _backend.PendingChunkUploadBytes;
    public long PublishedSequence => _mailbox.PublishedSequence;
    public bool GraphicsShutdownRequested => Volatile.Read(ref _graphicsShutdownRequested) != 0;
    public bool GraphicsResourcesReleased => Volatile.Read(ref _graphicsReleaseState) == 2;

    public void RequestGraphicsShutdown()
    {
        Interlocked.Exchange(ref _graphicsShutdownRequested, 1);
        Woken?.Invoke();
    }

    public bool TryReleaseGraphicsResourcesOnContextThread()
    {
        if (!GraphicsShutdownRequested) return false;
        BindOrValidateContextThread();
        if (GraphicsResourcesReleased) return true;
        if (Interlocked.CompareExchange(ref _graphicsReleaseState, 1, 0) != 0) return false;
        try
        {
            _backend.ReleaseGraphicsResourcesOnContextThread();
            Volatile.Write(ref _graphicsReleaseState, 2);
            return true;
        }
        catch
        {
            Volatile.Write(ref _graphicsReleaseState, 0);
            throw;
        }
    }

    public void Publish(in RenderFrameSnapshot snapshot)
    {
        _mailbox.Publish(in snapshot);
        Woken?.Invoke();
    }

    /// <summary>
    /// Reads the newest published frame. <paramref name="changed"/> ignores fields
    /// that do not alter the picture, so republishing an idle scene draws nothing.
    /// </summary>
    public bool TryGetSnapshot(out RenderFrameSnapshot snapshot, out bool changed, out bool cameraChanged)
    {
        changed = cameraChanged = false;
        if (_mailbox.TryReadLatest(ref _lastConsumedSequence, out RenderFrameSnapshot latest, out long ageUs))
        {
            changed = !_hasLastSnapshot || Picture(latest) != Picture(_lastSnapshot);
            cameraChanged = _hasLastSnapshot && latest.Camera != _lastSnapshot.Camera;
            _lastSnapshot = latest;
            _hasLastSnapshot = true;
            Interlocked.Exchange(ref _lastSnapshotAgeMicroseconds, ageUs);
        }
        snapshot = _lastSnapshot;
        return _hasLastSnapshot;

        static RenderFrameSnapshot Picture(in RenderFrameSnapshot frame) =>
            frame with { Delta = default, CollectDiagnostics = false, CollectGpuDiagnostics = false };
    }

    /// <summary>Runs only on the thread that owns the current OpenGL context.</summary>
    public bool RenderOnContextThread(in RenderFrameSnapshot snapshot)
    {
        BindOrValidateContextThread();
        if (GraphicsShutdownRequested)
        {
            TryReleaseGraphicsResourcesOnContextThread();
            return false;
        }

        _backend.Render(in snapshot);
        if (_backend.IsInitializationPending) return false;
        Interlocked.Increment(ref _renderCalls);
        return true;
    }

    private void BindOrValidateContextThread()
    {
        int current = Environment.CurrentManagedThreadId;
        int owner = Interlocked.CompareExchange(ref _contextOwnerThreadId, current, 0);
        if (owner == 0 || owner == current) return;

        throw new InvalidOperationException(
            $"OpenGL context ownership violation: render context belongs to thread {owner}, " +
            $"but rendering was requested from thread {current}. The render coordinator must " +
            "be created for the thread that owns the current native OpenGL context.");
    }
}
