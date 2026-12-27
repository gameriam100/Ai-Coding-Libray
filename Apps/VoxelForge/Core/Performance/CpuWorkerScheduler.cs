using System.Diagnostics;
using System.Threading;

namespace VoxelForge.Native;

internal readonly record struct CpuWorkerAdjustment(
    bool Changed,
    int PreviousLimit,
    int CurrentLimit,
    int MaximumLimit,
    string Reason,
    int PressureWindows,
    int HeadroomWindows);

/// <summary>
/// Controls background chunk-mesh concurrency while reserving CPU capacity for the
/// WPF/OpenGL thread and player simulation. It changes only internal worker limits;
/// it never edits saved graphics settings.
/// </summary>
internal sealed class CpuWorkerScheduler
{
    private readonly int _maximumWorkers;
    private readonly int _recommendedWorkers;
    private readonly int _minimumWorkers;
    private int _baselineLimit;
    private readonly int[] _jobsByConcurrency = new int[9];
    private readonly long[] _buildTicksByConcurrency = new long[9];
    private readonly long[] _allocatedBytesByConcurrency = new long[9];
    private readonly long[] _inputCellsByConcurrency = new long[9];
    private int _currentLimit;
    private int _activeWorkers;
    private int _peakActiveWorkers;
    private int _pressureWindows;
    private int _headroomWindows;
    private long _completedJobs;
    private long _cancelledJobs;
    private long _failedJobs;
    private long _totalAllocatedBytes;
    private long _totalInputCells;
    private long _lastAdjustmentTimestamp;
    private string _lastReason = "Initial CPU/RAM-safe profile";

    public CpuWorkerScheduler(CpuHardwareProfile profile)
    {
        _minimumWorkers = MinimumWorkers(profile.LogicalProcessorCount);
        _maximumWorkers = Math.Clamp(profile.MaximumSafeMeshWorkers, _minimumWorkers, 8);
        _recommendedWorkers = Math.Clamp(profile.RecommendedMeshWorkers, _minimumWorkers, _maximumWorkers);
        _currentLimit = _baselineLimit = _recommendedWorkers;
    }

    /// <summary>With 4 or more logical processors one worker starves streaming.</summary>
    public static int MinimumWorkers(int logicalProcessors) => logicalProcessors >= 4 ? 2 : 1;

    public int CurrentLimit => Volatile.Read(ref _currentLimit);
    public int MaximumLimit => _maximumWorkers;
    public int RecommendedLimit => _recommendedWorkers;
    public void SetFixedLimit(int limit)
    {
        int next = Math.Clamp(limit, _minimumWorkers, _maximumWorkers);
        Interlocked.Exchange(ref _currentLimit, next);
        _baselineLimit = next;
        _pressureWindows = 0;
        _headroomWindows = 0;
    }
    /// <summary>Nothing is left to build: forget the reductions made while it was busy.</summary>
    public void NoteIdle()
    {
        if (CurrentLimit >= _baselineLimit) return;
        Interlocked.Exchange(ref _currentLimit, _baselineLimit);
        _pressureWindows = 0;
        _headroomWindows = 0;
        _lastReason = "Restored while idle";
    }

    public int ActiveWorkers => Volatile.Read(ref _activeWorkers);
    public int PeakActiveWorkers => Volatile.Read(ref _peakActiveWorkers);

    public int WorkerStarted()
    {
        int active = Interlocked.Increment(ref _activeWorkers);
        UpdateMaximum(ref _peakActiveWorkers, active);
        return Math.Clamp(active, 1, 8);
    }

    /// <summary>
    /// Atomically joins the shared worker pool only when the current adaptive limit
    /// has capacity. Generation jobs use this to share CPU headroom with chunk builds
    /// without briefly incrementing peak concurrency above the configured limit.
    /// </summary>
    public bool TryWorkerStarted(out int activeWorkers)
    {
        int limit = CurrentLimit;
        while (true)
        {
            int current = Volatile.Read(ref _activeWorkers);
            if (current >= limit)
            {
                activeWorkers = current;
                return false;
            }

            int next = current + 1;
            if (Interlocked.CompareExchange(ref _activeWorkers, next, current) != current)
                continue;

            UpdateMaximum(ref _peakActiveWorkers, next);
            activeWorkers = next;
            return true;
        }
    }

    public void WorkerFinished()
    {
        int value = Interlocked.Decrement(ref _activeWorkers);
        if (value < 0) Interlocked.Exchange(ref _activeWorkers, 0);
    }

    public void RecordBuild(int concurrencyLevel, double milliseconds, long allocatedBytes, int inputCells)
    {
        int level = Math.Clamp(concurrencyLevel, 1, 8);
        Interlocked.Increment(ref _jobsByConcurrency[level]);
        Interlocked.Add(ref _buildTicksByConcurrency[level], ToStopwatchTicks(milliseconds));
        Interlocked.Add(ref _allocatedBytesByConcurrency[level], Math.Max(0, allocatedBytes));
        Interlocked.Add(ref _inputCellsByConcurrency[level], Math.Max(0, inputCells));
        Interlocked.Increment(ref _completedJobs);
        Interlocked.Add(ref _totalAllocatedBytes, Math.Max(0, allocatedBytes));
        Interlocked.Add(ref _totalInputCells, Math.Max(0, inputCells));
    }

    public void RecordCancelled() => Interlocked.Increment(ref _cancelledJobs);
    public void RecordFailed() => Interlocked.Increment(ref _failedJobs);

    public CpuWorkerAdjustment Evaluate(
        in PerformancePhaseSnapshot phase,
        bool backlog,
        int activeBuildJobs,
        bool interactive)
    {
        int previous = CurrentLimit;
        string reason = "No worker adjustment; insufficient queued mesh work or frame headroom";

        // Do not learn from idle callback gaps. Only adapt when chunk jobs are actually
        // competing with rendering and a backlog exists or workers are active.
        bool hasMeshWork = backlog || activeBuildJobs > 0 || phase.ChunkMeshBuildSamples > 0;
        if (!hasMeshWork || phase.FrameIntervalSamples < 8)
        {
            _pressureWindows = Math.Max(0, _pressureWindows - 1);
            _headroomWindows = 0;
            return new(false, previous, previous, _maximumWorkers, reason, _pressureWindows, _headroomWindows);
        }

        // GLWpfControl is event-driven (RenderContinuously=false), so callback gaps are
        // not a continuous FPS clock in the editor. Use callback intervals only while
        // the player camera is actively requesting frames.
        // Single long frames are normal while a backlog loads; then only averages count.
        double spike = backlog ? double.PositiveInfinity : 1.0;
        bool framePressure = interactive &&
            (phase.FrameIntervalAverageMs >= (backlog ? 33.0 : 23.0) || phase.FrameIntervalMaximumMs >= 70.0 * spike);
        bool cpuPressure = phase.CpuRenderAverageMs >= (backlog ? 16.0 : 10.0) || phase.CpuRenderMaximumMs >= 24.0 * spike;
        bool dispatcherPressure = phase.DispatcherLatenessAverageMs >= (backlog ? 16.0 : 6.0) ||
            phase.DispatcherLatenessMaximumMs >= 18.0 * spike;
        bool callbackPressure = phase.WpfCallbackAverageMs >= (backlog ? 30.0 : 18.0) ||
            phase.WpfCallbackMaximumMs >= 35.0 * spike;
        bool simulationPressure = interactive && phase.SimulationAverageMs >= 3.0;
        bool pressure = framePressure || cpuPressure || dispatcherPressure || callbackPressure || simulationPressure;

        bool hasQueueEvidence = backlog || phase.ChunkMeshQueueSamples > 0;
        bool hasFrameHeadroom = phase.CpuRenderSamples >= 4 && phase.WpfCallbackSamples >= 4 &&
            phase.DispatcherProbeSamples > 0 && phase.CpuRenderAverageMs < 8.0 &&
            phase.WpfCallbackAverageMs < 12.0 && phase.DispatcherLatenessAverageMs < 3.0 &&
            (!interactive || (phase.FrameIntervalSamples >= 8 && phase.FrameIntervalAverageMs <= 18.5 &&
                phase.FrameIntervalMaximumMs < 45.0 && phase.SimulationAverageMs < 2.5));

        if (pressure)
        {
            _pressureWindows++;
            _headroomWindows = 0;
            if (_pressureWindows >= 2 && previous > _minimumWorkers)
            {
                int next = previous - 1;
                Interlocked.Exchange(ref _currentLimit, next);
                _pressureWindows = 0;
                reason = DescribePressure(framePressure, cpuPressure, dispatcherPressure, callbackPressure, simulationPressure);
                _lastReason = reason;
                Interlocked.Exchange(ref _lastAdjustmentTimestamp, Stopwatch.GetTimestamp());
                return new(true, previous, next, _maximumWorkers, reason, _pressureWindows, _headroomWindows);
            }
            reason = "Frame/UI pressure detected; waiting for a second pressured window before reducing workers";
        }
        else if (backlog && activeBuildJobs >= previous && hasQueueEvidence && hasFrameHeadroom)
        {
            _headroomWindows++;
            _pressureWindows = 0;
            if (_headroomWindows >= 3 && previous < _maximumWorkers)
            {
                int next = previous + 1;
                Interlocked.Exchange(ref _currentLimit, next);
                _headroomWindows = 0;
                reason = "Three consecutive low-latency windows with queued mesh work; testing one additional worker";
                _lastReason = reason;
                Interlocked.Exchange(ref _lastAdjustmentTimestamp, Stopwatch.GetTimestamp());
                return new(true, previous, next, _maximumWorkers, reason, _pressureWindows, _headroomWindows);
            }
            reason = previous >= _maximumWorkers
                ? "CPU/RAM-safe worker limit reached; keeping the UI reserved"
                : "Frame headroom is available; collecting another window before testing one additional worker";
        }
        else
        {
            _pressureWindows = Math.Max(0, _pressureWindows - 1);
            _headroomWindows = 0;
        }

        return new(false, previous, previous, _maximumWorkers, reason, _pressureWindows, _headroomWindows);
    }

    public object CreateReport()
    {
        var levels = new List<object>(4);
        for (int level = 1; level <= _maximumWorkers; level++)
        {
            int jobs = Volatile.Read(ref _jobsByConcurrency[level]);
            long ticks = Interlocked.Read(ref _buildTicksByConcurrency[level]);
            long bytes = Interlocked.Read(ref _allocatedBytesByConcurrency[level]);
            long cells = Interlocked.Read(ref _inputCellsByConcurrency[level]);
            if (jobs == 0) continue;
            double totalMs = ticks * 1000.0 / Stopwatch.Frequency;
            levels.Add(new
            {
                Concurrency = level,
                Jobs = jobs,
                AverageBuildMilliseconds = totalMs / jobs,
                InputCellsPerSecond = totalMs > 0 ? cells / (totalMs / 1000.0) : 0,
                AverageAllocatedKbPerJob = bytes / (double)jobs / 1024.0,
                TotalAllocatedBytes = bytes
            });
        }

        return new
        {
            RecommendedStartingWorkers = _recommendedWorkers,
            CurrentWorkerLimit = CurrentLimit,
            MaximumCpuRamSafeWorkers = _maximumWorkers,
            ActiveWorkers = ActiveWorkers,
            PeakActiveWorkers = PeakActiveWorkers,
            CompletedMeshJobs = Interlocked.Read(ref _completedJobs),
            CancelledMeshJobs = Interlocked.Read(ref _cancelledJobs),
            FailedMeshJobs = Interlocked.Read(ref _failedJobs),
            TotalMeshAllocatedBytes = Interlocked.Read(ref _totalAllocatedBytes),
            TotalInputCells = Interlocked.Read(ref _totalInputCells),
            LastAdjustmentReason = _lastReason,
            LastAdjustmentAgeSeconds = _lastAdjustmentTimestamp == 0 ? null :
                (double?)Math.Max(0, (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastAdjustmentTimestamp)) / (double)Stopwatch.Frequency),
            ObservedConcurrencyLevels = levels,
            Note = "Concurrency levels are measured from real mesh builds. The scheduler starts from CPU/RAM detection and only increases worker count when a mesh backlog exists with sustained frame/UI headroom."
        };
    }

    private static string DescribePressure(bool frame, bool cpu, bool dispatcher, bool callback, bool simulation)
    {
        var causes = new List<string>(5);
        if (frame) causes.Add("frame interval");
        if (cpu) causes.Add("CPU render path");
        if (dispatcher) causes.Add("WPF dispatcher lateness");
        if (callback) causes.Add("WPF callback duration");
        if (simulation) causes.Add("player simulation");
        return "Reduced mesh workers to protect " + string.Join(", ", causes);
    }

    private static long ToStopwatchTicks(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds <= 0) return 0;
        return (long)Math.Min(long.MaxValue, milliseconds * Stopwatch.Frequency / 1000.0);
    }

    private static void UpdateMaximum(ref int location, int value)
    {
        int current = Volatile.Read(ref location);
        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref location, value, current);
            if (observed == current) return;
            current = observed;
        }
    }
}
