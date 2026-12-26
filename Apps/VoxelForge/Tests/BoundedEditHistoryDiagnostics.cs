namespace VoxelForge.Native;

internal static class BoundedEditHistoryDiagnostics
{
    private readonly record struct Snapshot(
        int WholeBlocks,
        int MaterializedMicrovoxels,
        int CompressedRegions,
        int Revision);

    public static void RunAll()
    {
        VerifyCompositeUndoRedoOrder();
        VerifyNewEditsDiscardRedo();
        VerifyCapacityRetainsNewestEntries();
        VerifyClearResetsBothDirections();
        VerifyPeekAndClearNotice();
        Console.WriteLine("PASS: bounded composite undo/redo preserves whole-block, materialized microvoxel, and compressed-region snapshots in order.");
    }

    private static void VerifyPeekAndClearNotice()
    {
        var history = new BoundedEditHistory<string>(2);
        int cleared = 0;
        history.Cleared += () => cleared++;
        if (history.TryPeekUndo(out _) || history.TryPeekRedo(out _))
            throw new InvalidOperationException("Nothing to peek at in an empty history.");
        history.PushUndo("a");
        history.PushUndo("b");
        if (!history.TryPeekUndo(out string top) || top != "b" || history.UndoCount != 2)
            throw new InvalidOperationException("Peeking must show the newest step and leave it there.");
        history.TryUndo("c", out _);
        if (!history.TryPeekRedo(out string next) || next != "c")
            throw new InvalidOperationException("Peeking redo must show the last undone state.");
        history.Clear();
        if (cleared != 1) throw new InvalidOperationException("Clear must be announced once.");
    }

    private static void VerifyCompositeUndoRedoOrder()
    {
        var history = new BoundedEditHistory<Snapshot>();
        Snapshot beforeFirstEdit = new(10, 20, 3, 1);
        Snapshot afterFirstEdit = new(11, 24, 3, 2);
        Snapshot afterSecondEdit = new(9, 24, 4, 3);

        history.PushUndo(beforeFirstEdit);
        history.PushUndo(afterFirstEdit);

        if (!history.TryUndo(afterSecondEdit, out Snapshot restoredFirst) ||
            restoredFirst != afterFirstEdit)
            throw new InvalidOperationException(
                "Undo must restore the most recent composite snapshot across all three storage layers.");

        if (!history.TryUndo(afterFirstEdit, out Snapshot restoredInitial) ||
            restoredInitial != beforeFirstEdit)
            throw new InvalidOperationException(
                "A second undo must restore the preceding composite snapshot in LIFO order.");

        if (history.TryUndo(beforeFirstEdit, out _))
            throw new InvalidOperationException("Undo must stop when the bounded history is empty.");

        if (!history.TryRedo(beforeFirstEdit, out Snapshot restoredSecond) ||
            restoredSecond != afterFirstEdit)
            throw new InvalidOperationException(
                "Redo must restore the first undone composite snapshot.");

        if (!history.TryRedo(afterFirstEdit, out Snapshot restoredLatest) ||
            restoredLatest != afterSecondEdit)
            throw new InvalidOperationException(
                "A second redo must restore the latest composite snapshot.");
    }

    private static void VerifyNewEditsDiscardRedo()
    {
        var history = new BoundedEditHistory<Snapshot>();
        Snapshot original = new(1, 2, 3, 1);
        Snapshot afterEdit = new(2, 3, 4, 2);

        history.PushUndo(original);
        if (!history.TryUndo(afterEdit, out Snapshot restored) || restored != original)
            throw new InvalidOperationException("Setup undo must restore the original composite state.");

        history.PushUndo(original);
        if (history.CanRedo || history.TryRedo(original, out _))
            throw new InvalidOperationException(
                "A new edit after undo must discard redo history instead of replaying a stale branch.");
    }

    private static void VerifyClearResetsBothDirections()
    {
        var history = new BoundedEditHistory<Snapshot>();
        Snapshot original = new(1, 2, 3, 1);
        Snapshot current = new(2, 3, 4, 2);
        history.PushUndo(original);
        if (!history.TryUndo(current, out Snapshot restored) || restored != original)
            throw new InvalidOperationException("Setup undo must create a redo entry before testing reset.");

        history.Clear();
        if (history.CanUndo || history.CanRedo ||
            history.TryUndo(original, out _) || history.TryRedo(original, out _))
            throw new InvalidOperationException(
                "Clearing edit history must remove both undo and redo snapshots.");
    }

    private static void VerifyCapacityRetainsNewestEntries()
    {
        var history = new BoundedEditHistory<Snapshot>(capacity: 3);
        Snapshot first = new(1, 1, 1, 1);
        Snapshot second = new(2, 2, 2, 2);
        Snapshot third = new(3, 3, 3, 3);
        Snapshot fourth = new(4, 4, 4, 4);
        Snapshot current = new(5, 5, 5, 5);

        history.PushUndo(first);
        history.PushUndo(second);
        history.PushUndo(third);
        history.PushUndo(fourth);

        if (!history.TryUndo(current, out Snapshot restoredFourth) || restoredFourth != fourth ||
            !history.TryUndo(fourth, out Snapshot restoredThird) || restoredThird != third ||
            !history.TryUndo(third, out Snapshot restoredSecond) || restoredSecond != second)
            throw new InvalidOperationException(
                "When history exceeds its limit, undo must retain the three newest entries in newest-first order.");

        if (history.TryUndo(second, out _))
            throw new InvalidOperationException(
                "The oldest entry must be discarded when the bounded undo capacity is exceeded.");
    }
}
