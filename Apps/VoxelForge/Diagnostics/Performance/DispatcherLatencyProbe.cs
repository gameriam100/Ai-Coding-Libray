using System.Diagnostics;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void StartDispatcherLatencyProbe()
    {
        if (Interlocked.Exchange(ref _dispatcherLatencyProbeRunning, 1) != 0) return;
        _dispatcherLatencyProbe.Change(100, 250);
    }

    private void StopDispatcherLatencyProbe()
    {
        Interlocked.Exchange(ref _dispatcherLatencyProbeRunning, 0);
        try { _dispatcherLatencyProbe.Change(Timeout.Infinite, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void DispatcherLatencyProbe_TimerTick(object? state)
    {
        if (Volatile.Read(ref _dispatcherLatencyProbeRunning) == 0 ||
            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished ||
            Interlocked.CompareExchange(ref _dispatcherProbeQueued, 1, 0) != 0)
            return;

        long queuedAt = Stopwatch.GetTimestamp();
        int pendingCallbacks = 2;

        void CompleteProbe()
        {
            if (Interlocked.Decrement(ref pendingCallbacks) == 0)
                Interlocked.Exchange(ref _dispatcherProbeQueued, 0);
        }

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                try
                {
                    if (Volatile.Read(ref _dispatcherLatencyProbeRunning) != 0)
                        _performancePhases.RecordDispatcherLateness(
                            Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
                }
                finally { CompleteProbe(); }
            }));
        }
        catch { CompleteProbe(); }

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try
                {
                    if (Volatile.Read(ref _dispatcherLatencyProbeRunning) != 0)
                        _performancePhases.RecordDispatcherBackgroundLateness(
                            Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
                }
                finally { CompleteProbe(); }
            }));
        }
        catch { CompleteProbe(); }
    }
}
