namespace VoxelForge.Native;

internal static class SelectionEditCommitDiagnostics
{
    public static void RunAll()
    {
        if (SelectionEditCommitRules.HasChanges(0, 0, 0))
            throw new InvalidOperationException("A no-op selection operation must not create an undo entry or schedule an autosave.");

        if (!SelectionEditCommitRules.HasChanges(0, 1, 0))
            throw new InvalidOperationException("Removing compressed cells outside the resident render window is still a world-data change.");

        if (!SelectionEditCommitRules.HasChanges(0, 4096, 0))
            throw new InvalidOperationException("Removing one compressed page must commit even when no render chunk is currently resident.");

        // Exercise a real descriptor-backed removal outside any implied resident
        // render window. Its data mutation must still participate in undo history.
        var remoteBounds = new MicroVoxelRegionBounds(
            1_000_000, 64, -1_000_000,
            1_000_015, 79, -999_985);
        var remoteStore = new MicroVoxelRegionStore();
        remoteStore.AddUniform(remoteBounds, 7);
        long remoteRemoved = remoteStore.RemoveOccupied(remoteBounds);
        if (remoteRemoved != 4096 || remoteStore.OccupiedCount != 0)
            throw new InvalidOperationException(
                "A remote compressed descriptor selection must remove exact occupancy without page materialization.");

        var history = new BoundedEditHistory<int>();
        if (SelectionEditCommitRules.HasChanges(0, 0, 0))
            history.PushUndo(100);
        if (history.CanUndo)
            throw new InvalidOperationException("A no-op selection must not consume an undo slot.");

        if (SelectionEditCommitRules.HasChanges(0, remoteRemoved, 0))
            history.PushUndo(100);
        if (!history.TryUndo(200, out int restoredSnapshot) || restoredSnapshot != 100)
            throw new InvalidOperationException(
                "A remote compressed removal must commit the pre-edit snapshot even with zero resident dirty chunks.");

        if (!SelectionEditCommitRules.HasChanges(1, 0, 0))
            throw new InvalidOperationException("A changed resident chunk must commit the selection snapshot.");

        if (!SelectionEditCommitRules.HasChanges(0, 0, 1))
            throw new InvalidOperationException("A custom-shape placement must commit the selection snapshot.");

        if (!SelectionEditCommitRules.HasChanges(2, 4096, 3))
            throw new InvalidOperationException("Mixed full-block, materialized, and compressed selection edits must commit as one transaction.");

        ThrowsArgumentOutOfRange(() => SelectionEditCommitRules.HasChanges(-1, 0, 0), "negative dirty chunk count");
        ThrowsArgumentOutOfRange(() => SelectionEditCommitRules.HasChanges(0, -1, 0), "negative removed microcell count");
        ThrowsArgumentOutOfRange(() => SelectionEditCommitRules.HasChanges(0, 0, -1), "negative custom-shape placement count");

        Console.WriteLine("PASS: selection edit commits include remote compressed removals and omit no-op undo entries.");
    }

    private static void ThrowsArgumentOutOfRange(Action action, string scenario)
    {
        try { action(); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException($"Selection commit rules accepted a negative {scenario}.");
    }
}
