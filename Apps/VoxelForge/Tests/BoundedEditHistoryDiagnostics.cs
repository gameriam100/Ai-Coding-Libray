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
        VerifyPendingReservationPreservesInterleavedEditOrder();
        VerifyDiscardedReservationPreservesRedo();
        VerifyCommittedReservationClearsRedo();
        VerifyCapacityRetainsNewestEntries();
        VerifyClearResetsBothDirections();
        Console.WriteLine("PASS: bounded composite undo/redo preserves whole-block, materialized microvoxel, and compressed-region snapshots in order.");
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


    private static void VerifyPendingReservationPreservesInterleavedEditOrder()
    {
        var history = new BoundedEditHistory<Snapshot>();
        Snapshot beforeSelection = new(10, 20, 3, 1);
        Snapshot afterPartialSelection = new(12, 24, 4, 2);
        Snapshot afterExternalEdit = new(13, 25, 4, 3);

        UndoHistoryReservation reservation = history.ReserveUndo(beforeSelection);
        if (history.CanUndo)
            throw new InvalidOperationException(
                "A pending selection reservation must not be undoable before its operation commits.");

        // A normal editor action begins after the selection has yielded to WPF.
        // Its pre-edit snapshot must remain above the pending selection snapshot.
        history.PushUndo(afterPartialSelection);
        if (!history.CommitUndo(reservation))
            throw new InvalidOperationException(
                "The selection reservation was lost when an interleaved edit was recorded.");

        if (!history.TryUndo(afterExternalEdit, out Snapshot restoredExternal) ||
            restoredExternal != afterPartialSelection)
            throw new InvalidOperationException(
                "Undo must revert the interleaved editor action before the earlier selection transaction.");

        if (!history.TryUndo(afterPartialSelection, out Snapshot restoredSelection) ||
            restoredSelection != beforeSelection)
            throw new InvalidOperationException(
                "The committed selection reservation must remain below later editor snapshots.");
    }

    private static void VerifyDiscardedReservationPreservesRedo()
    {
        var history = new BoundedEditHistory<Snapshot>();
        Snapshot original = new(1, 2, 3, 1);
        Snapshot afterEdit = new(2, 3, 4, 2);
        history.PushUndo(original);
        if (!history.TryUndo(afterEdit, out Snapshot restored) || restored != original ||
            !history.CanRedo)
            throw new InvalidOperationException("Undo setup did not create the expected redo entry.");

        UndoHistoryReservation reservation = history.ReserveUndo(original);
        if (!history.CanRedo)
            throw new InvalidOperationException("Reserving a possible no-op selection must not clear redo.");

        if (!history.DiscardUndo(reservation) || !history.CanRedo ||
            history.CanUndo ||
            !history.TryRedo(original, out Snapshot redone) || redone != afterEdit)
            throw new InvalidOperationException(
                "Discarding a no-op selection reservation must preserve the existing redo branch.");
    }

    private static void VerifyCommittedReservationClearsRedo()
    {
        var history = new BoundedEditHistory<Snapshot>();
        Snapshot original = new(1, 2, 3, 1);
        Snapshot afterEdit = new(2, 3, 4, 2);
        history.PushUndo(original);
        if (!history.TryUndo(afterEdit, out Snapshot restored) || restored != original ||
            !history.CanRedo)
            throw new InvalidOperationException("Undo setup did not create the expected redo entry.");

        UndoHistoryReservation reservation = history.ReserveUndo(original);
        if (!history.CommitUndo(reservation) || history.CanRedo ||
            !history.TryUndo(afterEdit, out Snapshot undone) || undone != original)
            throw new InvalidOperationException(
                "Committing a changed selection must create undo history and clear stale redo.");
    }

    private static void VerifyClearResetsBothDirections()
    {
        var history = new BoundedEditHistory<Snapshot>();
        Snapshot original = new(1, 2, 3, 1);
        Snapshot current = new(2, 3, 4, 2);
        history.PushUndo(original);
        if (!history.TryUndo(current, out Snapshot restored) || restored != original)
            throw new InvalidOperationException("Setup undo must create a redo entry before testing reset.");

        UndoHistoryReservation pending = history.ReserveUndo(original);
        history.Clear();
        if (history.CanUndo || history.CanRedo ||
            history.TryUndo(original, out _) || history.TryRedo(original, out _) ||
            history.CommitUndo(pending) || history.DiscardUndo(pending))
            throw new InvalidOperationException(
                "Clearing edit history must remove undo, redo, and pending snapshots.");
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
