namespace VoxelForge.Native;

internal sealed class PerformanceDiagnosticsTracker
{
    private const int SampleCapacity = 2048;
    private const int PhaseWindowCapacity = 180;
    private readonly PerformancePhaseCollector _phaseTimings;
    private readonly FrameSample[] _samples = new FrameSample[SampleCapacity];
    private readonly PhaseWindowSample[] _phaseWindows = new PhaseWindowSample[PhaseWindowCapacity];
    private int _phaseWindowCount;
    private int _nextPhaseWindow;
    private int _sampleCount;
    private int _nextSample;
    private long _windowStartTimestamp;
    private int _frameCount;
    private double _cpuMsTotal;
    private long _allocatedBytesTotal;
    private long _uploadedBytesTotal;
    private int _chunkDrawCallsTotal;
    private int _gridBuildCount;
    private double _gridBuildMsTotal;
    private double _gpuMsTotal;
    private int _gpuSampleCount;
    private double _frameIntervalMsTotal;
    private double _uploadCpuMsTotal;
    private double _gridUploadCpuMsTotal;
    private double _presentCpuMsTotal;
    private double _renderSubmissionCpuMsTotal;
    private long _dynamicBufferOrphanCountTotal;
    private long _dynamicBufferOrphanedBytesTotal;
    private int _gc0Start;
    private int _gc1Start;
    private int _gc2Start;
    private int _gc0StartDelta;
    private int _gc1StartDelta;
    private int _gc2StartDelta;
    private long _lastObservedGcInfoIndex = -1;
    private int _lastObservedGcCollectionCount;
    private double _gcPauseMillisecondsTotal;
    private double _gcPauseMillisecondsMaximum;
    private int _gcPauseSamples;

    public PerformanceDiagnosticsTracker(PerformancePhaseCollector phaseTimings)
    {
        _phaseTimings = phaseTimings;
    }

    public event Action<PerformancePhaseSnapshot>? PhaseWindowCompleted;

    public string? Record(
        in RenderFrameMetrics metrics,
        bool collectDetailedSamples,
        bool showWorkerDetails,
        bool showWpfDetails,
        bool showGpuDetails,
        bool showMemoryDetails)
    {
        if (_windowStartTimestamp == 0)
        {
            _windowStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            CaptureGcCounts();
        }

        ObserveGcPauseDurations();

        if (collectDetailedSamples && metrics.FrameCallbackIntervalMilliseconds > 0 && metrics.FrameCallbackIntervalMilliseconds <= 10000)
        {
            _samples[_nextSample] = new FrameSample(
                DateTime.UtcNow,
                metrics.FrameCallbackIntervalMilliseconds,
                metrics.CpuMilliseconds,
                metrics.GpuSamplesCompleted > 0 ? metrics.GpuMilliseconds / metrics.GpuSamplesCompleted : 0,
                metrics.AllocatedBytes,
                metrics.ChunkDrawCalls,
                metrics.UploadedBytes,
                metrics.UploadCpuMilliseconds,
                metrics.GridUploadCpuMilliseconds,
                metrics.PresentCpuMilliseconds,
                metrics.RenderSubmissionCpuMilliseconds,
                metrics.DynamicBufferOrphanCount,
                metrics.DynamicBufferOrphanedBytes,
                metrics.VoidPassCpuMilliseconds,
                metrics.FloorPassCpuMilliseconds,
                metrics.GridPassCpuMilliseconds,
                metrics.ChunkPassCpuMilliseconds);
            _nextSample = (_nextSample + 1) % SampleCapacity;
            _sampleCount = Math.Min(SampleCapacity, _sampleCount + 1);
        }

        _frameCount++;
        _cpuMsTotal += metrics.CpuMilliseconds;
        _allocatedBytesTotal += metrics.AllocatedBytes;
        _uploadedBytesTotal += metrics.UploadedBytes;
        _chunkDrawCallsTotal += metrics.ChunkDrawCalls;
        _frameIntervalMsTotal += metrics.FrameCallbackIntervalMilliseconds;
        _uploadCpuMsTotal += metrics.UploadCpuMilliseconds;
        _gridUploadCpuMsTotal += metrics.GridUploadCpuMilliseconds;
        _presentCpuMsTotal += metrics.PresentCpuMilliseconds;
        _renderSubmissionCpuMsTotal += metrics.RenderSubmissionCpuMilliseconds;
        _dynamicBufferOrphanCountTotal += metrics.DynamicBufferOrphanCount;
        _dynamicBufferOrphanedBytesTotal += metrics.DynamicBufferOrphanedBytes;
        if (metrics.GpuSamplesCompleted > 0)
        {
            _gpuMsTotal += metrics.GpuMilliseconds;
            _gpuSampleCount += metrics.GpuSamplesCompleted;
        }
        if (metrics.GridBuildMilliseconds > 0)
        {
            _gridBuildCount++;
            _gridBuildMsTotal += metrics.GridBuildMilliseconds;
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double elapsed = (now - _windowStartTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (elapsed < 1.0 || _frameCount == 0) return null;

        double averageCpu = _cpuMsTotal / _frameCount;
        double averageFrameInterval = _frameIntervalMsTotal / Math.Max(1, _frameCount);
        double renderedRate = _frameCount / Math.Max(0.001, elapsed);
        double averageGpu = _gpuSampleCount == 0 ? 0 : _gpuMsTotal / _gpuSampleCount;
        PerformancePhaseSnapshot phaseWindow = _phaseTimings.TakeWindowSnapshot();
        _phaseWindows[_nextPhaseWindow] = new PhaseWindowSample(DateTime.UtcNow, phaseWindow);
        _nextPhaseWindow = (_nextPhaseWindow + 1) % PhaseWindowCapacity;
        try { PhaseWindowCompleted?.Invoke(phaseWindow); } catch { /* Diagnostics must never interrupt rendering. */ }
        _phaseWindowCount = Math.Min(PhaseWindowCapacity, _phaseWindowCount + 1);

        _gc0StartDelta = GC.CollectionCount(0) - _gc0Start;
        _gc1StartDelta = GC.CollectionCount(1) - _gc1Start;
        _gc2StartDelta = GC.CollectionCount(2) - _gc2Start;
        string status = phaseWindow.FrameIntervalMaximumMs >= 50.0
            ? "Stutter detected"
            : phaseWindow.FrameIntervalAverageMs >= 25.0
                ? "Below 40 FPS"
                : "Running smoothly";
        string summary =
            $"Performance: {status}\n" +
            $"FPS: {renderedRate:0} estimated\n" +
            $"Frame time: {averageFrameInterval:0.0} ms average · {phaseWindow.FrameIntervalMaximumMs:0.0} ms worst\n" +
            $"Renderer CPU: {averageCpu:0.00} ms/frame\n";
        if (showWorkerDetails)
            summary += $"World building: {phaseWindow.ChunkMeshBuildSamples} mesh jobs · {phaseWindow.ChunkMeshBuildAverageMs:0.00} ms average · snapshot {phaseWindow.RenderSnapshotPreparationAverageMs:0.00} ms avg / {phaseWindow.RenderSnapshotPreparationMaximumMs:0.00} ms worst · {phaseWindow.ChunkMeshPeakWorkers} peak workers\n";
        if (phaseWindow.AutosaveSnapshotSamples > 0 || phaseWindow.AutosaveWriteSamples > 0)
            summary += $"Autosave: UI snapshot {phaseWindow.AutosaveSnapshotAverageMs:0.00} ms avg / {phaseWindow.AutosaveSnapshotMaximumMs:0.00} ms max ({phaseWindow.AutosaveSnapshotSamples}) · background write {phaseWindow.AutosaveWriteAverageMs:0.00} ms avg / {phaseWindow.AutosaveWriteMaximumMs:0.00} ms max ({phaseWindow.AutosaveWriteSamples})\n";
        if (showWpfDetails)
        {
            summary += $"Camera/UI: {phaseWindow.WpfCallbackAverageMs:0.0} ms avg · {phaseWindow.WpfCallbackMaximumMs:0.0} ms worst · dispatcher {phaseWindow.DispatcherLatenessAverageMs:0.0} ms · layout {phaseWindow.LayoutUpdatedCount}/s\\n";
            summary += $"Block preview: raycast {phaseWindow.PreviewRaycastAverageMs:0.00} ms avg / {phaseWindow.PreviewRaycastMaximumMs:0.00} ms max ({phaseWindow.PreviewRaycastSamples}) · update {phaseWindow.PreviewUpdateAverageMs:0.00} ms avg / {phaseWindow.PreviewUpdateMaximumMs:0.00} ms max ({phaseWindow.PreviewUpdateSamples})\\n";
        }
        if (showGpuDetails)
            summary += metrics.GpuTimingSupported
                ? (_gpuSampleCount > 0 ? $"GPU: {averageGpu:0.00} ms average\n" : "GPU: collecting samples\n")
                : "GPU: timing unavailable or not enabled\n";
        if (showMemoryDetails)
        {
            double allocatedKbPerFrame = _allocatedBytesTotal / (double)Math.Max(1, _frameCount) / 1024.0;
            summary += $"Memory: {allocatedKbPerFrame:0.0} KB allocated/frame · GC {_gc0StartDelta} / {_gc1StartDelta} / {_gc2StartDelta} (Gen 0/1/2) · pause {_gcPauseMillisecondsTotal:0.00} ms total / {_gcPauseMillisecondsMaximum:0.00} ms max ({_gcPauseSamples} pauses)\n";
        }
        summary = summary.TrimEnd();

        ResetWindow(now);
        return summary;
    }

    public object CreateExportData()
    {
        var percentiles = GetFrameIntervalPercentiles();
        var samples = new FrameSample[_sampleCount];
        int oldest = (_nextSample - _sampleCount + SampleCapacity) % SampleCapacity;
        for (int i = 0; i < _sampleCount; i++)
            samples[i] = _samples[(oldest + i) % SampleCapacity];

        var phaseWindows = new PhaseWindowSample[_phaseWindowCount];
        int oldestPhase = (_nextPhaseWindow - _phaseWindowCount + PhaseWindowCapacity) % PhaseWindowCapacity;
        for (int i = 0; i < _phaseWindowCount; i++)
            phaseWindows[i] = _phaseWindows[(oldestPhase + i) % PhaseWindowCapacity];

        double currentWindowSeconds = _windowStartTimestamp == 0
            ? 0
            : Math.Max(0.001, (System.Diagnostics.Stopwatch.GetTimestamp() - _windowStartTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency);

        return new
        {
            SampleCount = _sampleCount,
            PhaseWindowCount = _phaseWindowCount,
            ProcessGcCollectionsSinceWindowStart = new
            {
                Gen0 = GC.CollectionCount(0) - _gc0Start,
                Gen1 = GC.CollectionCount(1) - _gc1Start,
                Gen2 = GC.CollectionCount(2) - _gc2Start
            },
            GcPauseDurationsSinceWindowStart = new
            {
                TotalMilliseconds = _gcPauseMillisecondsTotal,
                MaximumMilliseconds = _gcPauseMillisecondsMaximum,
                PauseCount = _gcPauseSamples
            },
            PhaseWindows = phaseWindows,
            RollingCapacity = SampleCapacity,
            FrameCallbackIntervalMilliseconds = new
            {
                percentiles.Average,
                percentiles.P50,
                percentiles.P95,
                percentiles.P99,
                percentiles.Maximum,
                EstimatedAverageCallbacksPerSecond = 1000.0 / Math.Max(0.1, percentiles.Average),
                MedianCallbackRate = 1000.0 / Math.Max(0.1, percentiles.P50),
                OnePercentLowEstimate = 1000.0 / Math.Max(0.1, percentiles.P99)
            },
            CpuRenderMilliseconds = GetMetricPercentiles(static sample => sample.CpuRenderMilliseconds, includeZero: true),
            GpuRenderMilliseconds = GetMetricPercentiles(static sample => sample.GpuRenderMilliseconds, includeZero: false),
            CpuRenderPhaseMilliseconds = new
            {
                RenderSubmission = GetMetricPercentiles(static sample => sample.RenderSubmissionCpuMilliseconds, includeZero: true),
                CommandUploads = GetMetricPercentiles(static sample => sample.UploadCpuMilliseconds, includeZero: true),
                GridBufferUploads = GetMetricPercentiles(static sample => sample.GridUploadCpuMilliseconds, includeZero: true),
                ScaledFramePresentationCall = GetMetricPercentiles(static sample => sample.PresentCpuMilliseconds, includeZero: true),
                VoidPass = GetMetricPercentiles(static sample => sample.VoidPassCpuMilliseconds, includeZero: true),
                FloorPass = GetMetricPercentiles(static sample => sample.FloorPassCpuMilliseconds, includeZero: true),
                GridPass = GetMetricPercentiles(static sample => sample.GridPassCpuMilliseconds, includeZero: true),
                ChunkPass = GetMetricPercentiles(static sample => sample.ChunkPassCpuMilliseconds, includeZero: true)
            },
            DynamicBufferStreaming = new
            {
                OrphanCallsPerSecond = _dynamicBufferOrphanCountTotal / currentWindowSeconds,
                OrphanedBytesPerSecond = _dynamicBufferOrphanedBytesTotal / currentWindowSeconds,
                CurrentWindowSeconds = currentWindowSeconds
            },
            PhaseWindowPercentiles = new
            {
                Simulation = GetPhaseWindowPercentiles(static sample => sample.SimulationAverageMs, static sample => sample.SimulationSamples > 0),
                ChunkMeshBuild = GetPhaseWindowPercentiles(static sample => sample.ChunkMeshBuildAverageMs, static sample => sample.ChunkMeshBuildSamples > 0),
                ChunkMeshQueueWait = GetPhaseWindowPercentiles(static sample => sample.ChunkMeshQueueAverageMs, static sample => sample.ChunkMeshQueueSamples > 0),
                ChunkMeshAllocatedBytes = GetPhaseWindowPercentiles(static sample => sample.ChunkMeshAllocatedBytes, static sample => sample.ChunkMeshBuildSamples > 0),
                ChunkMeshInputCells = GetPhaseWindowPercentiles(static sample => sample.ChunkMeshInputCells, static sample => sample.ChunkMeshBuildSamples > 0),
                FrameIntervalAverage = GetPhaseWindowPercentiles(static sample => sample.FrameIntervalAverageMs, static sample => sample.FrameIntervalSamples > 0),
                CpuRenderAverage = GetPhaseWindowPercentiles(static sample => sample.CpuRenderAverageMs, static sample => sample.CpuRenderSamples > 0),
                GridPreparation = GetPhaseWindowPercentiles(static sample => sample.GridPreparationAverageMs, static sample => sample.GridPreparationSamples > 0),
                RenderSnapshotPreparation = GetPhaseWindowPercentiles(static sample => sample.RenderSnapshotPreparationAverageMs, static sample => sample.RenderSnapshotPreparationSamples > 0),
                WpfCallbackWall = GetPhaseWindowPercentiles(static sample => sample.WpfCallbackAverageMs, static sample => sample.WpfCallbackSamples > 0),
                DispatcherLateness = GetPhaseWindowPercentiles(static sample => sample.DispatcherLatenessAverageMs, static sample => sample.DispatcherProbeSamples > 0)
            },
            Samples = samples.Select(sample => new
            {
                sample.TimestampUtc,
                sample.FrameIntervalMilliseconds,
                sample.CpuRenderMilliseconds,
                sample.GpuRenderMilliseconds,
                sample.AllocatedBytes,
                sample.ChunkDrawCalls,
                sample.UploadedBytes,
                sample.UploadCpuMilliseconds,
                sample.GridUploadCpuMilliseconds,
                sample.PresentCpuMilliseconds,
                sample.RenderSubmissionCpuMilliseconds,
                sample.DynamicBufferOrphanCount,
                sample.DynamicBufferOrphanedBytes,
                sample.VoidPassCpuMilliseconds,
                sample.FloorPassCpuMilliseconds,
                sample.GridPassCpuMilliseconds,
                sample.ChunkPassCpuMilliseconds
            }).ToArray(),
            MeasurementNotes = new[]
            {
                "Samples are captured only when GLWpfControl invokes a render callback; event-driven idle gaps are not continuously rendered frames.",
                "CPU render submission, command uploads, grid-buffer uploads, and the scaled-frame presentation call are timed separately. These are CPU wall times around the calls and may include driver blocking.",
                "GPU time uses asynchronous OpenGL timer queries and may be unavailable or sampled less often. The query covers OpenGL clear/draw/scale GPU commands only.",
                "Simulation ticks, chunk-mesh worker execution/queue wait/allocations/input cell counts/peak concurrency, grid worker preparation, render-snapshot preparation, frame interval, CPU render time, WPF callback wall time, low-priority dispatcher lateness, and WPF LayoutUpdated counts are exported as one-second phase windows.",
                "WPF does not expose a reliable per-frame duration for DWM composition or physical display scan-out through GLWpfControl. Callback interval and dispatcher lateness are diagnostic proxies, not direct compositor timing. Exact composition/present analysis requires Windows ETW/GPUView."
            }
        };
    }

    public void Reset()
    {
        _sampleCount = 0;
        _nextSample = 0;
        Array.Clear(_samples);
        _windowStartTimestamp = 0;
        ResetWindowCounters();
        CaptureGcCounts();
    }

    private (double Average, double P50, double P95, double P99, double Maximum) GetFrameIntervalPercentiles()
    {
        if (_sampleCount == 0) return (0, 0, 0, 0, 0);
        var values = new double[_sampleCount];
        int oldest = (_nextSample - _sampleCount + SampleCapacity) % SampleCapacity;
        double total = 0, maximum = 0;
        for (int i = 0; i < _sampleCount; i++)
        {
            double value = _samples[(oldest + i) % SampleCapacity].FrameIntervalMilliseconds;
            values[i] = value;
            total += value;
            maximum = Math.Max(maximum, value);
        }
        Array.Sort(values);
        return (total / values.Length, Percentile(values, 0.50), Percentile(values, 0.95), Percentile(values, 0.99), maximum);
    }

    private (double Average, double P50, double P95, double P99, double Maximum) GetMetricPercentiles(
        Func<FrameSample, double> selector, bool includeZero)
    {
        if (_sampleCount == 0) return (0, 0, 0, 0, 0);
        var values = new List<double>(_sampleCount);
        int oldest = (_nextSample - _sampleCount + SampleCapacity) % SampleCapacity;
        for (int i = 0; i < _sampleCount; i++)
        {
            double value = selector(_samples[(oldest + i) % SampleCapacity]);
            if (includeZero || value > 0) values.Add(value);
        }
        if (values.Count == 0) return (0, 0, 0, 0, 0);
        values.Sort();
        double average = 0;
        foreach (double value in values) average += value;
        return (average / values.Count,
            Percentile(values, 0.50), Percentile(values, 0.95),
            Percentile(values, 0.99), values[^1]);
    }


    private (double Average, double P50, double P95, double P99, double Maximum) GetPhaseWindowPercentiles(
        Func<PerformancePhaseSnapshot, double> selector,
        Func<PerformancePhaseSnapshot, bool> include)
    {
        if (_phaseWindowCount == 0) return (0, 0, 0, 0, 0);
        var values = new List<double>(_phaseWindowCount);
        int oldest = (_nextPhaseWindow - _phaseWindowCount + PhaseWindowCapacity) % PhaseWindowCapacity;
        double total = 0;
        for (int i = 0; i < _phaseWindowCount; i++)
        {
            PerformancePhaseSnapshot timings = _phaseWindows[(oldest + i) % PhaseWindowCapacity].Timings;
            if (!include(timings)) continue;
            double value = selector(timings);
            values.Add(value);
            total += value;
        }
        if (values.Count == 0) return (0, 0, 0, 0, 0);
        values.Sort();
        return (total / values.Count, Percentile(values, 0.50), Percentile(values, 0.95),
            Percentile(values, 0.99), values[^1]);
    }

    private static double Percentile(List<double> sorted, double percentile)
    {
        if (sorted.Count == 0) return 0;
        int index = (int)Math.Ceiling(percentile * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return 0;
        int index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private void ResetWindow(long now)
    {
        _gcPauseMillisecondsTotal = 0;
        _gcPauseMillisecondsMaximum = 0;
        _gcPauseSamples = 0;
        _windowStartTimestamp = now;
        ResetWindowCounters();
        CaptureGcCounts();
    }

    private void ResetWindowCounters()
    {
        _frameCount = 0;
        _cpuMsTotal = 0;
        _allocatedBytesTotal = 0;
        _uploadedBytesTotal = 0;
        _chunkDrawCallsTotal = 0;
        _gridBuildCount = 0;
        _gridBuildMsTotal = 0;
        _gpuMsTotal = 0;
        _gpuSampleCount = 0;
        _frameIntervalMsTotal = 0;
        _uploadCpuMsTotal = 0;
        _gridUploadCpuMsTotal = 0;
        _presentCpuMsTotal = 0;
        _renderSubmissionCpuMsTotal = 0;
        _dynamicBufferOrphanCountTotal = 0;
        _dynamicBufferOrphanedBytesTotal = 0;
    }

    private void ObserveGcPauseDurations()
    {
        // Collection counters are cheap to sample each frame. Only request the
        // richer GC memory snapshot when a collection has actually completed.
        int collectionCount = GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2);
        if (collectionCount == _lastObservedGcCollectionCount) return;
        _lastObservedGcCollectionCount = collectionCount;
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        if (info.Index <= _lastObservedGcInfoIndex) return;
        _lastObservedGcInfoIndex = info.Index;
        foreach (TimeSpan pause in info.PauseDurations)
        {
            double milliseconds = Math.Max(0, pause.TotalMilliseconds);
            _gcPauseMillisecondsTotal += milliseconds;
            _gcPauseMillisecondsMaximum = Math.Max(_gcPauseMillisecondsMaximum, milliseconds);
            _gcPauseSamples++;
        }
    }

    private void CaptureGcCounts()
    {
        _gc0Start = GC.CollectionCount(0);
        _gc1Start = GC.CollectionCount(1);
        _gc2Start = GC.CollectionCount(2);
    }

    private readonly record struct FrameSample(
        DateTime TimestampUtc,
        double FrameIntervalMilliseconds,
        double CpuRenderMilliseconds,
        double GpuRenderMilliseconds,
        long AllocatedBytes,
        int ChunkDrawCalls,
        long UploadedBytes,
        double UploadCpuMilliseconds,
        double GridUploadCpuMilliseconds,
        double PresentCpuMilliseconds,
        double RenderSubmissionCpuMilliseconds,
        int DynamicBufferOrphanCount,
        long DynamicBufferOrphanedBytes,
        double VoidPassCpuMilliseconds,
        double FloorPassCpuMilliseconds,
        double GridPassCpuMilliseconds,
        double ChunkPassCpuMilliseconds);

    private readonly record struct PhaseWindowSample(DateTime CapturedAtUtc, PerformancePhaseSnapshot Timings);
}
