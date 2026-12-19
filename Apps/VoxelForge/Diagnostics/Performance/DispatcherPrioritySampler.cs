using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;

namespace VoxelForge.Native;

internal sealed record DispatcherPriorityLatencySummary(
    string Priority,
    int Samples,
    int SkippedSamples,
    double MinimumMilliseconds,
    double AverageMilliseconds,
    double P50Milliseconds,
    double P95Milliseconds,
    double MaximumMilliseconds);

internal sealed record DispatcherPriorityDiagnostics(
    DateTime CapturedAtUtc,
    int ProbeIntervalMilliseconds,
    IReadOnlyList<DispatcherPriorityLatencySummary> Priorities);

/// <summary>
/// Measures queue delay independently at several WPF dispatcher priorities.
/// A bounded sample buffer keeps percentile reporting useful without unbounded growth.
/// </summary>
internal sealed class DispatcherPrioritySampler
{
    private sealed class PrioritySlot
    {
        private readonly object _gate = new();
        private readonly List<double> _samples = new(256);
        private int _queued;
        private int _skipped;

        public void Enqueue(Dispatcher dispatcher, DispatcherPriority priority, Func<bool> shouldRecord,
            Action<DispatcherPriority, double> onSample)
        {
            if (System.Threading.Interlocked.CompareExchange(ref _queued, 1, 0) != 0)
            {
                System.Threading.Interlocked.Increment(ref _skipped);
                return;
            }

            long queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _ = dispatcher.BeginInvoke(priority, new Action(() =>
                {
                    try
                    {
                        if (!shouldRecord()) return;
                        double delay = System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
                        lock (_gate)
                        {
                            if (_samples.Count == 4096) _samples.RemoveAt(0);
                            _samples.Add(delay);
                        }
                        onSample(priority, delay);
                    }
                    finally
                    {
                        System.Threading.Interlocked.Exchange(ref _queued, 0);
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                System.Threading.Interlocked.Exchange(ref _queued, 0);
                System.Threading.Interlocked.Increment(ref _skipped);
            }
            catch (ObjectDisposedException)
            {
                System.Threading.Interlocked.Exchange(ref _queued, 0);
                System.Threading.Interlocked.Increment(ref _skipped);
            }
        }

        public DispatcherPriorityLatencySummary Snapshot(string name)
        {
            double[] values;
            lock (_gate) values = _samples.ToArray();
            Array.Sort(values);
            return new DispatcherPriorityLatencySummary(
                name,
                values.Length,
                System.Threading.Volatile.Read(ref _skipped),
                values.Length == 0 ? 0 : values[0],
                values.Length == 0 ? 0 : values.Average(),
                Percentile(values, 0.50),
                Percentile(values, 0.95),
                values.Length == 0 ? 0 : values[^1]);
        }

        public void Reset()
        {
            lock (_gate) _samples.Clear();
            System.Threading.Interlocked.Exchange(ref _skipped, 0);
        }

        private static double Percentile(double[] sorted, double percentile)
        {
            if (sorted.Length == 0) return 0;
            int index = Math.Clamp((int)Math.Ceiling(percentile * sorted.Length) - 1, 0, sorted.Length - 1);
            return sorted[index];
        }
    }

    private readonly (DispatcherPriority Priority, string Name, PrioritySlot Slot)[] _slots =
    [
        (DispatcherPriority.Render, "Render", new PrioritySlot()),
        (DispatcherPriority.Input, "Input", new PrioritySlot()),
        (DispatcherPriority.Normal, "Normal", new PrioritySlot()),
        (DispatcherPriority.Background, "Background", new PrioritySlot()),
        (DispatcherPriority.ContextIdle, "ContextIdle", new PrioritySlot())
    ];

    public void Sample(Dispatcher dispatcher, Func<bool> shouldRecord, Action<DispatcherPriority, double> onSample)
    {
        foreach (var slot in _slots)
            slot.Slot.Enqueue(dispatcher, slot.Priority, shouldRecord, onSample);
    }

    public void Reset()
    {
        foreach (var slot in _slots) slot.Slot.Reset();
    }

    public DispatcherPriorityDiagnostics Snapshot() =>
        new(DateTime.UtcNow, 250, _slots.Select(slot => slot.Slot.Snapshot(slot.Name)).ToArray());
}

public partial class MainWindow
{
    private readonly DispatcherPrioritySampler _dispatcherPrioritySampler = new();
}
