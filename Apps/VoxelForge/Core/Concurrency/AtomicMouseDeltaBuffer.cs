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
