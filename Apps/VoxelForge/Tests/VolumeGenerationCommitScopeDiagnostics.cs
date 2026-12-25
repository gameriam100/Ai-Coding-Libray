namespace VoxelForge.Native;

internal static class VolumeGenerationCommitScopeDiagnostics
{
    public static void RunAll()
    {
        MultipleBatchesShareOneUndoAndAutosaveCommit();
        CancellationRetainsAQueryablePartialTransaction();
        CancellationBeforeFirstBatchHasNoUndoOrSave();
        SupersededBatchesAreRejectedBeforeMutation();
        FailedBatchClosesTheSaveGateAndKeepsUndoProtection();
        Console.WriteLine("PASS: generation batches form one undoable, atomic-autosave transaction with explicit cancellation semantics.");
    }

    private static void MultipleBatchesShareOneUndoAndAutosaveCommit()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        int beginCount = 0, endCount = 0, undoCount = 0, applyCount = 0;
        using var scope = new VolumeGenerationCommitScope(
            lease,
            () => beginCount++,
            () => endCount++,
            () => undoCount++,
            _ => applyCount++);

        Equal(VolumeGenerationBatchCommitResult.Committed, scope.Commit(Batch(lease, 0)), "first batch commit");
        Equal(VolumeGenerationBatchCommitResult.Committed, scope.Commit(Batch(lease, 1)), "second batch commit");
        Equal(2L, scope.CommittedBatchCount, "committed batch count");
        scope.Complete();

        Equal(1, beginCount, "single autosave begin");
        Equal(1, endCount, "single autosave end");
        Equal(1, undoCount, "single undo snapshot");
        Equal(2, applyCount, "both batches applied");
        Equal(VolumeGenerationCommitStatus.Completed, scope.Status, "completed transaction state");
    }

    private static void CancellationRetainsAQueryablePartialTransaction()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        int beginCount = 0, endCount = 0, undoCount = 0, applied = 0;
        var scope = new VolumeGenerationCommitScope(
            lease, () => beginCount++, () => endCount++, () => undoCount++, _ => applied++);

        scope.Commit(Batch(lease, 0));
        scope.Cancel();
        scope.Cancel(); // Closing twice must not publish a second autosave.
        Equal(1, applied, "partial data retained");
        Equal(1, beginCount, "one autosave batch begins");
        Equal(1, endCount, "partial commit publishes one save request");
        Equal(1, undoCount, "partial commit has one undo entry");
        Equal(VolumeGenerationCommitStatus.CancelledWithPartialChanges, scope.Status, "partial cancellation state");
    }

    private static void CancellationBeforeFirstBatchHasNoUndoOrSave()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        int beginCount = 0, endCount = 0, undoCount = 0;
        var scope = new VolumeGenerationCommitScope(
            lease, () => beginCount++, () => endCount++, () => undoCount++, _ => { });
        scope.Cancel();

        Equal(0, beginCount, "no autosave batch before first mutation");
        Equal(0, endCount, "no empty autosave commit");
        Equal(0, undoCount, "no empty undo entry");
        Equal(VolumeGenerationCommitStatus.CancelledWithoutChanges, scope.Status, "empty cancellation state");
    }

    private static void SupersededBatchesAreRejectedBeforeMutation()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        int beginCount = 0, undoCount = 0, applyCount = 0, endCount = 0;
        var scope = new VolumeGenerationCommitScope(
            lease, () => beginCount++, () => endCount++, () => undoCount++, _ => applyCount++);

        VolumeGenerationBatch batch = Batch(lease, 0);
        gate.BeginGeneration(); // Supersedes the original lease before world commit.
        Equal(
            VolumeGenerationBatchCommitResult.StaleGenerationRejected,
            scope.Commit(batch),
            "superseded batch rejection");
        scope.Cancel();

        Equal(0, beginCount, "stale batch starts no autosave");
        Equal(0, undoCount, "stale batch captures no undo");
        Equal(0, applyCount, "stale batch mutates no world");
        Equal(0, endCount, "stale batch closes no empty autosave");
    }

    private static void FailedBatchClosesTheSaveGateAndKeepsUndoProtection()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        int beginCount = 0, endCount = 0, undoCount = 0;
        var scope = new VolumeGenerationCommitScope(
            lease,
            () => beginCount++,
            () => endCount++,
            () => undoCount++,
            _ => throw new InvalidOperationException("synthetic apply failure"));

        Throws<InvalidOperationException>(() => scope.Commit(Batch(lease, 0)), "apply failure");
        Equal(1, beginCount, "failed apply began autosave batch");
        Equal(1, endCount, "failed apply closed autosave batch");
        Equal(1, undoCount, "failed apply has undo protection");
        Equal(VolumeGenerationCommitStatus.CancelledWithPartialChanges, scope.Status, "failed apply outcome");
        scope.Dispose();
        Equal(1, endCount, "dispose cannot close twice");
    }

    private static VolumeGenerationBatch Batch(VolumeGenerationLease lease, long index)
    {
        var descriptor = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15), 1);
        return new VolumeGenerationBatch(
            lease.GenerationId, index, 0, 0, [descriptor], null, 128);
    }

    private static void Equal<T>(T expected, T actual, string scenario)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{scenario}: expected {expected}, got {actual}.");
    }

    private static void Throws<TException>(Action action, string scenario) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"{scenario}: expected {typeof(TException).Name}.");
    }
}
