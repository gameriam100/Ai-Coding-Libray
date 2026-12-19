using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

internal sealed class AtomicMouseDeltaBuffer
{
    private double _x;
    private double _y;

    public void Add(double x, double y)
    {
        AddAtomic(ref _x, x);
        AddAtomic(ref _y, y);
    }

    public (double X, double Y) Consume()
    {
        double x = Interlocked.Exchange(ref _x, 0.0);
        double y = Interlocked.Exchange(ref _y, 0.0);
        return (x, y);
    }

    public void Clear()
    {
        Interlocked.Exchange(ref _x, 0.0);
        Interlocked.Exchange(ref _y, 0.0);
    }

    public double Magnitude => Math.Abs(Volatile.Read(ref _x)) + Math.Abs(Volatile.Read(ref _y));

    private static void AddAtomic(ref double location, double value)
    {
        double current;
        double next;
        do
        {
            current = Volatile.Read(ref location);
            next = current + value;
        }
        while (Interlocked.CompareExchange(ref location, next, current) != current);
    }
}

internal readonly record struct PlayerMotionSnapshot(int Revision, Point3D Eye, double Yaw, double Pitch);

internal sealed class PlayerMotionMailbox
{
    private readonly object _sync = new();
    private PlayerMotionSnapshot? _pending;
    private int _activeRevision;

    public void SetRevision(int revision, bool clearPending)
    {
        lock (_sync)
        {
            _activeRevision = revision;
            if (clearPending) _pending = null;
        }
    }

    public bool Publish(PlayerMotionSnapshot snapshot)
    {
        lock (_sync)
        {
            if (snapshot.Revision != _activeRevision) return false;
            _pending = snapshot;
            return true;
        }
    }

    public PlayerMotionSnapshot? TakeLatest()
    {
        lock (_sync)
        {
            PlayerMotionSnapshot? snapshot = _pending;
            _pending = null;
            return snapshot;
        }
    }

    public void Clear() => TakeLatest();
}
