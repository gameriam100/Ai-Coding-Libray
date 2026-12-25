namespace VoxelForge.Native;

internal enum VolumeGenerationCommitStatus : byte
{
    Open = 0,
    Completed = 1,
    CancelledWithoutChanges = 2,
    CancelledWithPartialChanges = 3
}

internal enum VolumeGenerationBatchCommitResult : byte
{
    Committed = 0,
    StaleGenerationRejected = 1
}

/// <summary>
/// Groups every accepted batch from one generation request into one undo entry and
/// one autosave manifest commit. Cancellation keeps already accepted batches as one
/// undoable partial operation; cancellation before the first accepted batch changes
/// neither the world nor undo history.
/// </summary>
internal sealed class VolumeGenerationCommitScope : IDisposable
{
    private readonly VolumeGenerationLease _lease;
    private readonly Action _beginAutosaveBatch;
    private readonly Action _endAutosaveBatch;
    private readonly Action _captureUndo;
    private readonly Action<VolumeGenerationBatch> _applyBatch;
    private bool _autosaveBatchStarted;
    private bool _undoCaptured;
    private bool _closed;
    private long _committedBatches;

    public long GenerationId => _lease.GenerationId;
    public long CommittedBatchCount => _committedBatches;
    public bool HasCommittedChanges => _committedBatches != 0;
    public VolumeGenerationCommitStatus Status { get; private set; } = VolumeGenerationCommitStatus.Open;

    public VolumeGenerationCommitScope(
        VolumeGenerationLease lease,
        Action beginAutosaveBatch,
        Action endAutosaveBatch,
        Action captureUndo,
        Action<VolumeGenerationBatch> applyBatch)
    {
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
        _beginAutosaveBatch = beginAutosaveBatch ?? throw new ArgumentNullException(nameof(beginAutosaveBatch));
        _endAutosaveBatch = endAutosaveBatch ?? throw new ArgumentNullException(nameof(endAutosaveBatch));
        _captureUndo = captureUndo ?? throw new ArgumentNullException(nameof(captureUndo));
        _applyBatch = applyBatch ?? throw new ArgumentNullException(nameof(applyBatch));
        if (!lease.IsCurrent)
            throw new OperationCanceledException("A superseded generation cannot open a world commit transaction.");
    }

    /// <summary>
    /// Applies a single immutable batch on the caller's world-owning thread. The
    /// generation lease is checked immediately before the first mutation callback.
    /// A stale batch is rejected without creating an undo entry or save batch.
    /// </summary>
    public VolumeGenerationBatchCommitResult Commit(VolumeGenerationBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ThrowIfClosed();
        if (batch.GenerationId != GenerationId || !batch.IsCurrent(_lease))
            return VolumeGenerationBatchCommitResult.StaleGenerationRejected;

        if (!_autosaveBatchStarted)
        {
            _beginAutosaveBatch();
            _autosaveBatchStarted = true;
        }

        if (!_undoCaptured)
        {
            try
            {
                _captureUndo();
                _undoCaptured = true;
            }
            catch
            {
                Close(VolumeGenerationCommitStatus.CancelledWithoutChanges);
                throw;
            }
        }

        // The caller applies descriptors/pages synchronously on the dispatcher.
        // A newer generation cannot interleave with this callback on that thread.
        try
        {
            _applyBatch(batch);
            _committedBatches = checked(_committedBatches + 1L);
        }
        catch
        {
            // Already committed batches deliberately remain as one partial,
            // undoable transaction; the caller may report the failed generation.
            Close(_committedBatches == 0
                ? VolumeGenerationCommitStatus.CancelledWithoutChanges
                : VolumeGenerationCommitStatus.CancelledWithPartialChanges);
            throw;
        }

        return VolumeGenerationBatchCommitResult.Committed;
    }

    public void Complete()
    {
        ThrowIfClosed();
        Close(VolumeGenerationCommitStatus.Completed);
    }

    public void Cancel()
    {
        if (_closed) return;
        Close(_committedBatches == 0
            ? VolumeGenerationCommitStatus.CancelledWithoutChanges
            : VolumeGenerationCommitStatus.CancelledWithPartialChanges);
    }

    public void Dispose() => Cancel();

    private void Close(VolumeGenerationCommitStatus status)
    {
        if (_closed) return;
        _closed = true;
        Status = status;
        if (_autosaveBatchStarted)
        {
            _autosaveBatchStarted = false;
            _endAutosaveBatch();
        }
    }

    private void ThrowIfClosed()
    {
        if (_closed)
            throw new InvalidOperationException("The generation commit transaction is already closed.");
    }
}
