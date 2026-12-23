namespace VoxelForge.Native;

internal readonly record struct OrderedMouseDeltaSnapshot(long Sequence, double X, double Y);

internal sealed class AtomicMouseDeltaBuffer
{
    private readonly object _sync = new();
    private double _x;
    private double _y;
    private long _sequence;

    public void Add(double x, double y)
    {
        lock (_sync)
        {
            _x += x;
            _y += y;
            _sequence++;
        }
    }

    public OrderedMouseDeltaSnapshot ConsumeOrdered()
    {
        lock (_sync)
        {
            var snapshot = new OrderedMouseDeltaSnapshot(_sequence, _x, _y);
            _x = 0;
            _y = 0;
            return snapshot;
        }
    }

    public (double X, double Y) Consume()
    {
        OrderedMouseDeltaSnapshot snapshot = ConsumeOrdered();
        return (snapshot.X, snapshot.Y);
    }

    public void Clear()
    {
        lock (_sync)
        {
            _x = 0;
            _y = 0;
        }
    }

    public double Magnitude
    {
        get
        {
            lock (_sync)
                return Math.Abs(_x) + Math.Abs(_y);
        }
    }

    public long Sequence
    {
        get
        {
            lock (_sync)
                return _sequence;
        }
    }
}
