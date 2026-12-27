namespace VoxelForge.Native;

/// <summary>
/// Bounded undo/redo stacks for immutable editor snapshots. A single snapshot
/// value keeps related world representations in lockstep during history moves.
/// </summary>
internal sealed class BoundedEditHistory<TSnapshot> where TSnapshot : notnull
{
    private readonly Stack<TSnapshot> _undo = new();
    private readonly Stack<TSnapshot> _redo = new();
    private readonly int _capacity;

    public BoundedEditHistory(int capacity = 40)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public bool CanUndo => _undo.Count != 0;
    public bool CanRedo => _redo.Count != 0;
    public int UndoCount => _undo.Count;
    /// <summary>Changes on Clear, so work begun on an older world can see it is stale.</summary>
    public int Generation { get; private set; }
    public event Action? Cleared;

    public bool TryPeekUndo(out TSnapshot snapshot) => _undo.TryPeek(out snapshot!);
    public bool TryPeekRedo(out TSnapshot snapshot) => _redo.TryPeek(out snapshot!);

    private long _budget = long.MaxValue;
    private Func<TSnapshot, ISet<object>, long>? _cost;

    /// <summary>
    /// Drops the oldest steps once the kept snapshots cost more than the budget. The set
    /// lets the cost count data that several steps share only once.
    /// </summary>
    public void SetBudget(long budget, Func<TSnapshot, ISet<object>, long> cost)
    {
        _budget = budget;
        _cost = cost;
    }

    /// <summary>
    /// Records the pre-edit snapshot and starts a new history branch.
    /// </summary>
    public void PushUndo(TSnapshot snapshot)
    {
        _undo.Push(snapshot);
        _redo.Clear();
        TrimOldest(_undo);
    }

    /// <summary>
    /// Moves the current state to redo and returns the latest pre-edit state.
    /// </summary>
    public bool TryUndo(TSnapshot current, out TSnapshot previous)
    {
        if (_undo.Count == 0)
        {
            previous = default!;
            return false;
        }

        _redo.Push(current);
        previous = _undo.Pop();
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

        _undo.Push(current);
        TrimOldest(_undo);
        next = _redo.Pop();
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        Generation++;
        Cleared?.Invoke();
    }

    private void TrimOldest(Stack<TSnapshot> stack)
    {
        int keep = _capacity;
        if (_cost is not null)
        {
            // The newest step is always kept.
            var counted = new HashSet<object>(ReferenceEqualityComparer.Instance);
            long total = 0;
            foreach (TSnapshot item in _redo) total += _cost(item, counted);
            int affordable = 0;
            foreach (TSnapshot item in _undo)
            {
                total += _cost(item, counted);
                if (total > _budget && affordable > 0) break;
                affordable++;
            }
            keep = Math.Min(keep, Math.Max(1, affordable));
        }
        if (stack.Count <= keep)
            return;

        // Stack enumeration is newest-first. Preserve that order while retaining
        // the newest snapshots; reversing the entire stack before Take() would
        // discard recent edits and invert the history after the limit is reached.
        TSnapshot[] newestFirst = stack.ToArray();
        stack.Clear();
        for (int index = Math.Min(keep, newestFirst.Length) - 1; index >= 0; index--)
            stack.Push(newestFirst[index]);
    }
}
