namespace VoxelForge.Native;

internal readonly record struct RevisionedMailboxValue<T>(int Revision, T Value);

internal sealed class RevisionedLatestMailbox<T>
{
    private readonly object _sync = new();
    private RevisionedMailboxValue<T>? _pending;
    private int _activeRevision;

    public void SetRevision(int revision, bool clearPending)
    {
        lock (_sync)
        {
            _activeRevision = revision;
            if (clearPending) _pending = null;
        }
    }

    public bool Publish(int revision, T value)
    {
        lock (_sync)
        {
            if (revision != _activeRevision) return false;
            _pending = new RevisionedMailboxValue<T>(revision, value);
            return true;
        }
    }

    public RevisionedMailboxValue<T>? TakeLatest()
    {
        lock (_sync)
        {
            RevisionedMailboxValue<T>? snapshot = _pending;
            _pending = null;
            return snapshot;
        }
    }

    public void Clear() => TakeLatest();
}
