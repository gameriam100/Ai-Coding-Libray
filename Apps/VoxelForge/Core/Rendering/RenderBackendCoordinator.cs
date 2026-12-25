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
    private int _contextOwnerThreadId;
    private int _renderCalls;
    private long _lastSnapshotAgeMicroseconds;
    private int _graphicsShutdownRequested;
    private int _graphicsReleaseState;

    public RenderBackendCoordinator(IVoxelRenderBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public int ContextOwnerThreadId => Volatile.Read(ref _contextOwnerThreadId);
    public int RenderCalls => Volatile.Read(ref _renderCalls);
    public long LastSnapshotAgeMicroseconds => Interlocked.Read(ref _lastSnapshotAgeMicroseconds);
    public RenderFrameMetrics LastFrameMetrics => _backend.LastFrameMetrics;
    public bool HasPendingUploads => _backend.HasPendingUploads;
    public long PendingChunkUploadBytes => _backend.PendingChunkUploadBytes;
    public long PublishedSequence => _mailbox.PublishedSequence;
    public bool GraphicsShutdownRequested => Volatile.Read(ref _graphicsShutdownRequested) != 0;
    public bool GraphicsResourcesReleased => Volatile.Read(ref _graphicsReleaseState) == 2;

    public void RequestGraphicsShutdown() => Interlocked.Exchange(ref _graphicsShutdownRequested, 1);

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

    public void Publish(in RenderFrameSnapshot snapshot) => _mailbox.Publish(in snapshot);

    /// <summary>
    /// Runs only on the thread that owns the current OpenGL context. The native
    /// GameWindow can reuse the last published frame while supplying a fresh delta.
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
