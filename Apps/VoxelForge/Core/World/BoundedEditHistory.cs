namespace VoxelForge.Native;

internal readonly record struct UndoHistoryReservation(long Id);

/// <summary>
/// Bounded undo/redo stacks for immutable editor snapshots. A single snapshot
/// value keeps related world representations in lockstep during history moves.
/// Pending reservations let long-running editor operations preserve their
/// chronological position without committing no-op edits or clearing redo.
/// </summary>
internal sealed class BoundedEditHistory<TSnapshot> where TSnapshot : notnull
{
    private readonly record struct UndoEntry(
        long Id,
        TSnapshot Snapshot,
        bool IsCommitted,
        long HistoryVersionAtReservation);

    private readonly Stack<UndoEntry> _undo = new();
    private readonly Stack<TSnapshot> _redo = new();
    private readonly int _capacity;
    private long _nextId;
    private long _historyVersion;

    public BoundedEditHistory(int capacity = 40)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public bool CanUndo => _undo.TryPeek(out UndoEntry entry) && entry.IsCommitted;
    public bool CanRedo => _redo.Count != 0;

    /// <summary>
    /// Records a committed pre-edit snapshot and starts a new history branch.
    /// </summary>
    public void PushUndo(TSnapshot snapshot)
    {
        _undo.Push(new UndoEntry(
            NextId(), snapshot, IsCommitted: true,
            HistoryVersionAtReservation: _historyVersion));
        _historyVersion = checked(_historyVersion + 1);
        TrimOldest(_undo);
        _redo.Clear();
    }

    /// <summary>
    /// Places a not-yet-committed snapshot at the start of a long-running edit.
    /// It preserves history order but does not clear redo until the edit commits.
    /// </summary>
    public UndoHistoryReservation ReserveUndo(TSnapshot snapshot)
    {
        var reservation = new UndoHistoryReservation(NextId());
        _undo.Push(new UndoEntry(
            reservation.Id, snapshot, IsCommitted: false,
            HistoryVersionAtReservation: _historyVersion));
        TrimOldest(_undo);
        return reservation;
    }

    /// <summary>
    /// Commits an earlier reservation in place. Later edits remain above it in
    /// the undo stack; their history branch already cleared redo when they began.
    /// </summary>
    public bool CommitUndo(UndoHistoryReservation reservation)
    {
        UndoEntry[] newestFirst = _undo.ToArray();
        int index = Array.FindIndex(newestFirst,
            entry => entry.Id == reservation.Id && !entry.IsCommitted);
        if (index < 0)
            return false;

        UndoEntry entry = newestFirst[index];
        newestFirst[index] = entry with { IsCommitted = true };
        RebuildUndo(newestFirst);

        if (_historyVersion == entry.HistoryVersionAtReservation)
            _redo.Clear();

        _historyVersion = checked(_historyVersion + 1);
        TrimOldest(_undo);
        return true;
    }

    /// <summary>
    /// Discards a no-op/canceled reservation without disturbing later edit
    /// snapshots or an existing redo branch.
    /// </summary>
    public bool DiscardUndo(UndoHistoryReservation reservation)
    {
        UndoEntry[] newestFirst = _undo.ToArray();
        int index = Array.FindIndex(newestFirst,
            entry => entry.Id == reservation.Id && !entry.IsCommitted);
        if (index < 0)
            return false;

        UndoEntry[] remaining = new UndoEntry[newestFirst.Length - 1];
        if (index > 0)
            Array.Copy(newestFirst, 0, remaining, 0, index);
        if (index < newestFirst.Length - 1)
            Array.Copy(newestFirst, index + 1, remaining, index,
                newestFirst.Length - index - 1);
        RebuildUndo(remaining);
        return true;
    }

    /// <summary>
    /// Moves the current state to redo and returns the latest committed pre-edit state.
    /// </summary>
    public bool TryUndo(TSnapshot current, out TSnapshot previous)
    {
        if (!CanUndo)
        {
            previous = default!;
            return false;
        }

        UndoEntry entry = _undo.Pop();
        _redo.Push(current);
        previous = entry.Snapshot;
        _historyVersion = checked(_historyVersion + 1);
        return true;
    }

    /// <summary>
    /// Moves the current state to undo and returns the most recently undone state.
    /// </summary>
    public bool TryRedo(TSnapshot current, out TSnapshot next)
    {
        if (_redo.Count == 0)
        {
            next = default!;
            return false;
        }

        _undo.Push(new UndoEntry(
            NextId(), current, IsCommitted: true,
            HistoryVersionAtReservation: _historyVersion));
        TrimOldest(_undo);
        next = _redo.Pop();
        _historyVersion = checked(_historyVersion + 1);
        return true;
    }

    public void Clear()
    {
        if (_undo.Count == 0 && _redo.Count == 0)
            return;
        _undo.Clear();
        _redo.Clear();
        _historyVersion = checked(_historyVersion + 1);
    }

    private long NextId() => _nextId = checked(_nextId + 1);

    private void RebuildUndo(IReadOnlyList<UndoEntry> newestFirst)
    {
        _undo.Clear();
        for (int index = newestFirst.Count - 1; index >= 0; index--)
            _undo.Push(newestFirst[index]);
    }

    private void TrimOldest(Stack<UndoEntry> stack)
    {
        if (stack.Count <= _capacity)
            return;

        // Stack enumeration is newest-first. Preserve that order while retaining
        // the newest entries; pending reservations are subject to the same history
        // capacity as committed edits.
        UndoEntry[] newestFirst = stack.ToArray();
        stack.Clear();
        for (int index = Math.Min(_capacity, newestFirst.Length) - 1; index >= 0; index--)
            stack.Push(newestFirst[index]);
    }
}
