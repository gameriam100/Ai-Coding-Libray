using System.Threading;

namespace VoxelForge.Native;

/// <summary>
/// Owns the boundary between UI-produced render state and API-specific rendering.
/// The first render call binds the backend to the current graphics-context thread.
/// Calls from another thread fail fast instead of silently issuing GL commands from
/// a thread where the context is not current.
/// </summary>
internal sealed class RenderBackendCoordinator
{
    private readonly IVoxelRenderBackend _backend;
    private readonly RenderFrameMailbox _mailbox = new();
    private long _lastConsumedSequence;
    private RenderFrameSnapshot _lastSnapshot;
    private bool _hasLastSnapshot;
    private int _contextOwnerThreadId;
    private int _renderCalls;
    private long _lastSnapshotAgeMicroseconds;
    private int _graphicsShutdownRequested;
    private int _graphicsReleaseState; // 0=not started, 1=in progress, 2=completed

    public RenderBackendCoordinator(IVoxelRenderBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public int ContextOwnerThreadId => Volatile.Read(ref _contextOwnerThreadId);
    public int RenderCalls => Volatile.Read(ref _renderCalls);
    public long LastSnapshotAgeMicroseconds => Interlocked.Read(ref _lastSnapshotAgeMicroseconds);
    public RenderFrameMetrics LastFrameMetrics => _backend.LastFrameMetrics;
    public bool HasPendingUploads => _backend.HasPendingUploads;
    public long PublishedSequence => _mailbox.PublishedSequence;
    public bool GraphicsShutdownRequested => Volatile.Read(ref _graphicsShutdownRequested) != 0;
    public bool GraphicsResourcesReleased => Volatile.Read(ref _graphicsReleaseState) == 2;

    public void RequestGraphicsShutdown() => Interlocked.Exchange(ref _graphicsShutdownRequested, 1);

    /// <summary>
    /// Releases backend GPU resources on the thread that owns the current graphics context.
    /// Returns false until shutdown was requested; repeated completed calls are harmless.
    /// A failed release may be retried by a later context callback.
    /// </summary>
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

    public    /// <summary>
    /// Must be invoked only from the thread on which the OpenGL context is current.
    /// The native OpenTK window owns this thread and reuses the latest immutable
    /// snapshot while advancing only the per-frame delta.
    /// </summary>
    public bool RenderLatestOnContextThread(bool reuseLastSnapshot = false, TimeSpan frameDelta = default)
    {
        BindOrValidateContextThread();
        if (GraphicsShutdownRequested)
        {
            TryReleaseGraphicsResourcesOnContextThread();
            return false;
        }

        if (_mailbox.TryReadLatest(ref _lastConsumedSequence, out RenderFrameSnapshot latest, out long ageUs))
        {
            _lastSnapshot = latest;
            _hasLastSnapshot = true;
            Interlocked.Exchange(ref _lastSnapshotAgeMicroseconds, ageUs);
        }
        else if (!reuseLastSnapshot || !_hasLastSnapshot)
        {
            return false;
        }

        RenderFrameSnapshot snapshot = _lastSnapshot;
        if (reuseLastSnapshot)
            snapshot = snapshot with { Delta = frameDelta };

        _backend.Render(in snapshot);
        if (_backend.IsInitializationPending) return false;
        Interlocked.Increment(ref _renderCalls);
        return true;
    }
alse;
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
            $"but rendering was requested from thread {current}. Create a new render coordinator " +
            "after creating and making the native graphics context current on its owner thread.");
    }
}
