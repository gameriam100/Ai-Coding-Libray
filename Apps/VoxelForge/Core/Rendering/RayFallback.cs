using System;
using System.Collections.Concurrent;
using System.Threading;

namespace VoxelForge.Native;

/// <summary>
/// Chunks whose ray data did not fit on the GPU. The render thread asks here for a
/// triangle rebuild, so their 3D blocks stay visible.
/// </summary>
internal static class RayFallback
{
    private static readonly ConcurrentQueue<(int X, int Y, int Z)> Pending = new();
    private static int _requests, _driverErrors;

    public static Action? Requested { get; set; }
    public static int Requests => Volatile.Read(ref _requests);
    public static int DriverErrors => Volatile.Read(ref _driverErrors);

    public static void Request((int X, int Y, int Z) key, bool driverError)
    {
        Interlocked.Increment(ref _requests);
        if (driverError) Interlocked.Increment(ref _driverErrors);
        Pending.Enqueue(key);
        Requested?.Invoke();
    }

    public static bool TryTake(out (int X, int Y, int Z) key) => Pending.TryDequeue(out key);
}
