using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private enum BenchmarkRenderStage
    {
        CurrentSettings,
        SkyOnly,
        VoidOnly,
        FloorOnly,
        GridOnly,
        BlocksOnly,
        ParticlesOnly,
        EditorOverlaysOnly,
        AllPasses
    }

    private sealed record CpuBenchmarkResult(string Name, double AverageMilliseconds, long AverageAllocatedBytes, int OutputVertices, int Iterations, string OutputLabel = "vertices");
    private sealed record RenderBenchmarkResult(string Name, int Frames, double AverageCpuMilliseconds, double AverageGpuMilliseconds,
        double AverageFrameMilliseconds, double P95FrameMilliseconds, double AverageAllocatedBytes, double AverageDrawCalls,
        double AverageUploadedBytes, double PassCpuMilliseconds);
    private sealed record BenchmarkReport(DateTime CapturedAtUtc, bool Completed, string? StopReason,
        IReadOnlyList<CpuBenchmarkResult> CpuTests, IReadOnlyList<RenderBenchmarkResult> RenderTests,
        PerformancePhaseSnapshot InGamePhases, DispatcherQueueWaitSummary DispatcherQueueWait,
        DispatcherQueueWaitSummary BackgroundDispatcherQueueWait, DispatcherPriorityDiagnostics DispatcherPriorities,
        SystemResourceSnapshot? Resources,
        IReadOnlyList<SystemResourceSnapshot> ResourceSamples, AudioEngineDiagnostics Audio,
        int WorldBlocks, int PopulatedChunks, string GraphicsRenderer, string GraphicsApi);

    private static readonly (BenchmarkRenderStage Stage, string Label)[] BenchmarkRenderPlan =
    [
        (BenchmarkRenderStage.CurrentSettings, "Current scene"),
        (BenchmarkRenderStage.SkyOnly, "Sky pass"),
        (BenchmarkRenderStage.VoidOnly, "Void pass"),
        (BenchmarkRenderStage.FloorOnly, "Floor pass"),
        (BenchmarkRenderStage.GridOnly, "Grid pass"),
        (BenchmarkRenderStage.BlocksOnly, "Block/chunk pass"),
        (BenchmarkRenderStage.ParticlesOnly, "Particle pass"),
        (BenchmarkRenderStage.EditorOverlaysOnly, "Editor overlay pass"),
        (BenchmarkRenderStage.AllPasses, "All render passes")
    ];

    private readonly DispatcherTimer _benchmarkTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(50)
    };
    private readonly List<CpuBenchmarkResult> _benchmarkCpuResults = new();
    private readonly List<RenderBenchmarkResult> _benchmarkRenderResults = new();
    private readonly List<double> _benchmarkCpuSamples = new();
    private readonly List<double> _benchmarkGpuSamples = new();
    private readonly List<double> _benchmarkFrameSamples = new();
    private readonly List<double> _benchmarkAllocationSamples = new();
    private readonly List<double> _benchmarkDrawCallSamples = new();
    private readonly List<double> _benchmarkUploadSamples = new();
    private readonly List<double> _benchmarkPassCpuSamples = new();
    private readonly List<SystemResourceSnapshot> _benchmarkResourceSamples = new();
    private bool _benchmarkRunning;
    private bool _benchmarkCollectRenderSamples;
    private int _benchmarkStageIndex = -1;
    private long _benchmarkStageStartTimestamp;
    private long _benchmarkMeasureStartTimestamp;
    private BenchmarkRenderStage _benchmarkRenderStage = BenchmarkRenderStage.CurrentSettings;
    private BenchmarkReport? _lastBenchmarkReport;
    private bool _benchmarkCompositionRenderingAttached;
    private SystemResourceSnapshot? _lastBenchmarkResourceSnapshot;
    private CancellationTokenSource? _benchmarkCancellation;
    private int _automatedBaselineRunsRemaining;
    private int _automatedBaselineRunIndex;
    private string _automatedBaselineScene = "custom";

    private void InitializeBenchmarkSuite()
    {
        _benchmarkTimer.Tick += BenchmarkTimer_Tick;
    }

    private async void RunBenchmark_Click(object sender, RoutedEventArgs e)
    {
        if (_benchmarkRunning || !_openGlAvailable || _renderShutdown.IsCancellationRequested) return;

        if (_automatedBaselineRunsRemaining == 0)
        {
            _automatedBaselineRunsRemaining = 1;
            _automatedBaselineRunIndex = 0;
            _automatedBaselineScene = _voxels.Count == 0 ? "empty" : "standard-or-custom";
        }

        _benchmarkRunning = true;
        _benchmarkCollectRenderSamples = false;
        _benchmarkStageIndex = -1;
        _benchmarkCpuResults.Clear();
        _benchmarkRenderResults.Clear();
        _benchmarkResourceSamples.Clear();
        _lastBenchmarkReport = null;
        _benchmarkCancellation?.Dispose();
        CancellationTokenSource benchmarkCancellation = new();
        _benchmarkCancellation = benchmarkCancellation;
        RunBenchmarkButton.IsEnabled = false;
        StopBenchmarkButton.Visibility = Visibility.Visible;
        BenchmarkResultsText.Visibility = Visibility.Visible;
        BenchmarkResultsText.Text = "Running CPU tests…";
        BenchmarkStatusText.Text = "Testing block mesh generation and grid preparation";
        _performancePhases.TakeWindowSnapshot();
        _performancePhases.ResetDispatcherQueueWaitSummary();
        _dispatcherPrioritySampler.Reset();
        _performanceDiagnostics.Reset();
        UpdateResourceMonitorLifecycle();
        _resourceMetricsTimer.Start();
        if (_systemResourceMonitor?.Latest is { } initialResourceSample)
            _benchmarkResourceSamples.Add(initialResourceSample);

        // Keep synchronous GUI/edit diagnostics out of dispatcher latency samples.
        // They intentionally block the UI thread and would otherwise dominate the
        // input/background wait measurements before the render benchmark begins.
        Dictionary<string, int> layerBases = new(_blockLayerBases, StringComparer.Ordinal);
        try { _benchmarkCpuResults.AddRange(RunGuiDiagnosticSuite()); }
        catch (Exception ex) { _benchmarkCpuResults.Add(new CpuBenchmarkResult("GUI diagnostic failed: " + ex.GetType().Name, 0, 0, 0, 0)); }
        try { _benchmarkCpuResults.AddRange(RunLiveWorldEditDiagnostic(benchmarkCancellation.Token)); }
        catch (OperationCanceledException) { FinishBenchmark(false, "Stopped during live block-edit diagnostics"); return; }
        catch (Exception ex) { _benchmarkCpuResults.Add(new CpuBenchmarkResult("GUI/live block-edit diagnostic failed: " + ex.GetType().Name, 0, 0, 0, 0)); }
        CancellationToken benchmarkToken = benchmarkCancellation.Token;
        bool greedy = _greedyMeshingEnabled;
        bool faceCull = _blockFaceCullingEnabled;
        bool ao = _blockAmbientOcclusionEnabled;
        bool sunlight = _blockSunlightShadingEnabled;
        try
        {
            BlockDefinition[] blockDefinitions = _blocks.ToArray();
            List<CpuBenchmarkResult> cpuResults = await Task.Run(
                () => RunCpuBenchmarkSuite(layerBases, blockDefinitions, greedy, faceCull, ao, sunlight, benchmarkToken),
                benchmarkToken);
            if (!_benchmarkRunning || benchmarkToken.IsCancellationRequested) return;
            _benchmarkCpuResults.AddRange(cpuResults);
            _performancePhases.SetEnabled(true);
            StartDispatcherLatencyProbe();
            _benchmarkCollectRenderSamples = true;
            _benchmarkStageIndex = -1;
            BeginNextBenchmarkRenderStage();
            _benchmarkTimer.Start();
            OpenGlViewport?.InvalidateVisual();
        }
        catch (OperationCanceledException)
        {
            FinishBenchmark(false, "Stopped by user");
        }
        catch (Exception ex)
        {
            FinishBenchmark(false, $"CPU tests failed: {ex.Message}");
        }
    }

    private void StopBenchmark_Click(object sender, RoutedEventArgs e)
    {
        if (!_benchmarkRunning) return;
        _benchmarkCancellation?.Cancel();
        FinishBenchmark(false, "Stopped by user");
    }

    private void ShutdownBenchmarkSuite()
    {
        _benchmarkTimer.Stop();
        if (_benchmarkCompositionRenderingAttached)
        {
            CompositionTarget.Rendering -= BenchmarkComposition_Rendering;
            _benchmarkCompositionRenderingAttached = false;
        }
        _benchmarkCancellation?.Cancel();
        _benchmarkCancellation?.Dispose();
        _benchmarkCancellation = null;
        _benchmarkCollectRenderSamples = false;
        _benchmarkRunning = false;
        _resourceMetricsTimer.Stop();
        _systemResourceMonitor?.Dispose();
        _systemResourceMonitor = null;
    }

    private void BeginNextBenchmarkRenderStage()
    {
        _benchmarkStageIndex++;
        if (_benchmarkStageIndex >= BenchmarkRenderPlan.Length)
        {
            FinishBenchmark(true, null);
            return;
        }

        if (!_benchmarkCompositionRenderingAttached)
        {
            CompositionTarget.Rendering += BenchmarkComposition_Rendering;
            _benchmarkCompositionRenderingAttached = true;
        }

        var item = BenchmarkRenderPlan[_benchmarkStageIndex];
        _benchmarkRenderStage = item.Stage;
        _benchmarkStageStartTimestamp = Stopwatch.GetTimestamp();
        _benchmarkMeasureStartTimestamp = _benchmarkStageStartTimestamp + (long)(0.25 * Stopwatch.Frequency);
        _benchmarkCpuSamples.Clear();
        _benchmarkGpuSamples.Clear();
        _benchmarkFrameSamples.Clear();
        _benchmarkAllocationSamples.Clear();
        _benchmarkDrawCallSamples.Clear();
        _benchmarkUploadSamples.Clear();
        _benchmarkPassCpuSamples.Clear();
        BenchmarkStatusText.Text = $"Render test {_benchmarkStageIndex + 1}/{BenchmarkRenderPlan.Length}: {item.Label}";
        BenchmarkResultsText.Text = $"{BenchmarkStatusText.Text}\nWarming up…";
        OpenGlViewport?.InvalidateVisual();
    }

    private void BenchmarkComposition_Rendering(object? sender, EventArgs e)
    {
        if (_benchmarkRunning && _benchmarkCollectRenderSamples &&
            OpenGlViewport is { IsVisible: true } && WindowState != WindowState.Minimized)
            OpenGlViewport.InvalidateVisual();
    }

    private void BenchmarkTimer_Tick(object? sender, EventArgs e)
    {
        if (!_benchmarkRunning || !_benchmarkCollectRenderSamples) return;
        long now = Stopwatch.GetTimestamp();
        double elapsed = (now - _benchmarkStageStartTimestamp) / (double)Stopwatch.Frequency;
        if (elapsed < 0.95) return;

        var stage = BenchmarkRenderPlan[_benchmarkStageIndex];
        if (_benchmarkFrameSamples.Count > 0)
            _benchmarkRenderResults.Add(CreateRenderBenchmarkResult(stage.Label));
        else
            _benchmarkRenderResults.Add(new RenderBenchmarkResult(stage.Label, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        BeginNextBenchmarkRenderStage();
    }

    private RenderQualitySettings ApplyBenchmarkRenderQuality(RenderQualitySettings quality) => _benchmarkRenderStage switch
    {
        BenchmarkRenderStage.SkyOnly => quality with { ShowGrid = false, DrawSkyPass = true, DrawVoidPass = false, DrawFloorPass = false, DrawGridPass = false, DrawChunkPass = false, DrawParticlePass = false, DrawEditorOverlays = false },
        BenchmarkRenderStage.VoidOnly => quality with { ShowGrid = false, DrawSkyPass = false, DrawVoidPass = true, DrawFloorPass = false, DrawGridPass = false, DrawChunkPass = false, DrawParticlePass = false, DrawEditorOverlays = false },
        BenchmarkRenderStage.FloorOnly => quality with { ShowGrid = false, DrawSkyPass = false, DrawVoidPass = false, DrawFloorPass = true, DrawGridPass = false, DrawChunkPass = false, DrawParticlePass = false, DrawEditorOverlays = false },
        BenchmarkRenderStage.GridOnly => quality with { ShowGrid = true, DrawSkyPass = false, DrawVoidPass = false, DrawFloorPass = false, DrawGridPass = true, DrawChunkPass = false, DrawParticlePass = false, DrawEditorOverlays = false },
        BenchmarkRenderStage.BlocksOnly => quality with { ShowGrid = false, DrawSkyPass = false, DrawVoidPass = false, DrawFloorPass = false, DrawGridPass = false, DrawChunkPass = true, DrawParticlePass = false, DrawEditorOverlays = false },
        BenchmarkRenderStage.ParticlesOnly => quality with { ShowGrid = false, DrawSkyPass = false, DrawVoidPass = false, DrawFloorPass = false, DrawGridPass = false, DrawChunkPass = false, DrawParticlePass = true, DrawEditorOverlays = false },
        BenchmarkRenderStage.EditorOverlaysOnly => quality with { ShowGrid = false, DrawSkyPass = false, DrawVoidPass = false, DrawFloorPass = false, DrawGridPass = false, DrawChunkPass = false, DrawParticlePass = false, DrawEditorOverlays = true },
        BenchmarkRenderStage.AllPasses => quality with { ShowGrid = true, DrawSkyPass = true, DrawVoidPass = true, DrawFloorPass = true, DrawGridPass = true, DrawChunkPass = true, DrawParticlePass = true, DrawEditorOverlays = true },
        _ => quality
    };

    private void RecordBenchmarkFrame(RenderFrameMetrics metrics)
    {
        if (!_benchmarkRunning || !_benchmarkCollectRenderSamples ||
            Stopwatch.GetTimestamp() < _benchmarkMeasureStartTimestamp) return;
        _benchmarkCpuSamples.Add(metrics.CpuMilliseconds);
        if (metrics.GpuSamplesCompleted > 0 && metrics.GpuMilliseconds > 0)
            _benchmarkGpuSamples.Add(metrics.GpuMilliseconds / metrics.GpuSamplesCompleted);
        if (metrics.FrameCallbackIntervalMilliseconds > 0)
            _benchmarkFrameSamples.Add(metrics.FrameCallbackIntervalMilliseconds);
        _benchmarkAllocationSamples.Add(metrics.AllocatedBytes);
        _benchmarkDrawCallSamples.Add(metrics.TotalDrawCalls);
        _benchmarkUploadSamples.Add(metrics.UploadedBytes);
        double passCpu = _benchmarkRenderStage switch
        {
            BenchmarkRenderStage.SkyOnly => metrics.SkyPassCpuMilliseconds,
            BenchmarkRenderStage.VoidOnly => metrics.VoidPassCpuMilliseconds,
            BenchmarkRenderStage.FloorOnly => metrics.FloorPassCpuMilliseconds,
            BenchmarkRenderStage.GridOnly => metrics.GridPassCpuMilliseconds,
            BenchmarkRenderStage.BlocksOnly => metrics.ChunkPassCpuMilliseconds,
            BenchmarkRenderStage.ParticlesOnly => metrics.ParticlePassCpuMilliseconds,
            BenchmarkRenderStage.EditorOverlaysOnly => metrics.EditorOverlayPassCpuMilliseconds,
            _ => metrics.CpuMilliseconds
        };
        _benchmarkPassCpuSamples.Add(passCpu);
    }

    private RenderBenchmarkResult CreateRenderBenchmarkResult(string name)
    {
        double passCpu = Average(_benchmarkPassCpuSamples);
        return new RenderBenchmarkResult(name, _benchmarkCpuSamples.Count,
            Average(_benchmarkCpuSamples), Average(_benchmarkGpuSamples), Average(_benchmarkFrameSamples),
            Percentile(_benchmarkFrameSamples, 0.95), Average(_benchmarkAllocationSamples),
            Average(_benchmarkDrawCallSamples), Average(_benchmarkUploadSamples), passCpu);
    }

    private void FinishBenchmark(bool completed, string? reason)
    {
        if (!_benchmarkRunning) return;
        _benchmarkTimer.Stop();
        if (_benchmarkCompositionRenderingAttached)
        {
            CompositionTarget.Rendering -= BenchmarkComposition_Rendering;
            _benchmarkCompositionRenderingAttached = false;
        }
        _benchmarkCollectRenderSamples = false;
        _benchmarkRenderStage = BenchmarkRenderStage.CurrentSettings;
        _benchmarkRunning = false;
        StopDispatcherLatencyProbe();
        _lastBenchmarkResourceSnapshot = _systemResourceMonitor?.Latest;
        PerformancePhaseSnapshot phases = _performancePhases.TakeWindowSnapshot();
        DispatcherQueueWaitSummary dispatcherQueueWait = _performancePhases.GetDispatcherQueueWaitSummary();
        DispatcherQueueWaitSummary backgroundDispatcherQueueWait = _performancePhases.GetDispatcherBackgroundQueueWaitSummary();
        DispatcherPriorityDiagnostics dispatcherPriorities = _dispatcherPrioritySampler.Snapshot();
        _lastPerformancePhaseWindow = phases;
        _lastPerformancePhaseWindowUtc = DateTime.UtcNow;
        if (_lastBenchmarkResourceSnapshot is { } finalSample &&
            (_benchmarkResourceSamples.Count == 0 || _benchmarkResourceSamples[^1].TimestampUtc != finalSample.TimestampUtc))
            _benchmarkResourceSamples.Add(finalSample);
        AudioEngineDiagnostics audio = _positionalAudio?.GetDiagnostics() ?? new AudioEngineDiagnostics(0, 24, 0, 0, 0, 0, 0, 0);
        _lastBenchmarkReport = new BenchmarkReport(DateTime.UtcNow, completed, reason,
            _benchmarkCpuResults.ToArray(), _benchmarkRenderResults.ToArray(), phases, dispatcherQueueWait, backgroundDispatcherQueueWait,
            dispatcherPriorities, _lastBenchmarkResourceSnapshot, _benchmarkResourceSamples.ToArray(), audio, _voxels.Count, _cellsByChunk.Count,
            _renderBackend.GpuRenderer, _renderBackend.ApiName);
        _resourceMetricsTimer.Stop();
        _systemResourceMonitor?.Dispose();
        _systemResourceMonitor = null;
        if (HasPendingChunkWork())
            EnsureWorkerSchedulerSampling();
        else
            _performancePhases.SetEnabled(false);
        RunBenchmarkButton.IsEnabled = true;
        StopBenchmarkButton.Visibility = Visibility.Collapsed;
        BenchmarkStatusText.Text = completed ? "Tests complete" : reason ?? "Tests stopped";
        BenchmarkResultsText.Text = BuildBenchmarkSummary(_lastBenchmarkReport);
        if (_automatedBaselineRunsRemaining > 0)
        {
            if (completed)
            {
                _automatedBaselineRunIndex++;
                try
                {
                    SaveAutomatedBaselineCapture(_automatedBaselineScene, _automatedBaselineRunIndex);
                    _automatedBaselineRunsRemaining--;
                    BenchmarkStatusText.Text = $"Full diagnostic capture {_automatedBaselineRunIndex}/3 saved";
                }
                catch (Exception ex)
                {
                    _automatedBaselineRunsRemaining = 0;
                    BenchmarkStatusText.Text = $"Baseline save failed: {ex.Message}";
                }
                if (_automatedBaselineRunsRemaining > 0)
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        if (!_benchmarkRunning && !_renderShutdown.IsCancellationRequested)
                            RunBenchmark_Click(this, new RoutedEventArgs());
                    }));
                else
                    BenchmarkStatusText.Text = $"Full diagnostic capture saved: {_automatedBaselineScene}";
            }
            else
            {
                _automatedBaselineRunsRemaining = 0;
                BenchmarkStatusText.Text = "Automated baseline sequence stopped; partial report retained in memory.";
            }
        }
        _benchmarkCancellation?.Dispose();
        _benchmarkCancellation = null;
        OpenGlViewport?.InvalidateVisual();
    }

    private void SaveAutomatedBaselineCapture(string scene, int runIndex)
    {
        string outputFolder = ResolveDiagnosticOutputFolder();
        Directory.CreateDirectory(outputFolder);
        string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = Path.Combine(outputFolder, $"diagnostic-{scene}-run-{runIndex:00}-{timestamp}.json");
        string json = System.Text.Json.JsonSerializer.Serialize(CreatePerformanceReport(),
            new System.Text.Json.JsonSerializerOptions(JsonOptions) { WriteIndented = false });
        File.WriteAllText(path, json);

        foreach (string stalePath in Directory.EnumerateFiles(outputFolder, "diagnostic-*.json", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Skip(3))
        {
            try { File.Delete(stalePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private string ResolveDiagnosticOutputFolder()
    {
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? directory = new DirectoryInfo(start);
            for (int depth = 0; directory is not null && depth < 10; depth++, directory = directory.Parent)
            {
                if (Directory.Exists(Path.Combine(directory.FullName, ".git")) && Directory.Exists(Path.Combine(directory.FullName, "Apps", "VoxelForge")))
                    return Path.Combine(directory.FullName, "Apps", "VoxelForge", "Diagnostics", "Results");
            }
        }
        return Path.Combine(AppDataFolder, "Diagnostics", "Results");
    }
    private static string BuildBenchmarkSummary(BenchmarkReport report)
    {
        var lines = new List<string>
        {
            report.Completed ? "BENCHMARK COMPLETE" : "BENCHMARK PARTIAL",
            $"Render tests: {report.RenderTests.Count} · CPU tests: {report.CpuTests.Count}"
        };
        foreach (var result in report.RenderTests)
            lines.Add($"{result.Name}: {result.Frames} frames · CPU {result.AverageCpuMilliseconds:0.00} ms (pass {result.PassCpuMilliseconds:0.00}) · GPU {FormatBenchmarkGpu(result.AverageGpuMilliseconds)} · frame {result.AverageFrameMilliseconds:0.0}/{result.P95FrameMilliseconds:0.0} ms avg/p95 · alloc {FormatResourceBytes((ulong)Math.Max(0, result.AverageAllocatedBytes))}/frame · {result.AverageDrawCalls:0.0} draws · {FormatResourceBytes((ulong)Math.Max(0, result.AverageUploadedBytes))}/frame");
        foreach (var result in report.CpuTests)
            lines.Add($"{result.Name}: {result.AverageMilliseconds:0.00} ms · {FormatResourceBytes(result.AverageAllocatedBytes)} allocated · {result.OutputVertices:N0} {result.OutputLabel}");
        PerformancePhaseSnapshot phase = report.InGamePhases;
        lines.Add($"Workloads avg ms/samples: sim {phase.SimulationAverageMs:0.00}/{phase.SimulationSamples} · camera {phase.CameraUpdateAverageMs:0.00}/{phase.CameraUpdateSamples} · edit {phase.EditTickAverageMs:0.00}/{phase.EditTickSamples} · particles {phase.ParticleTickAverageMs:0.00}/{phase.ParticleTickSamples}");
        lines.Add($"Chunks/grid avg ms/samples: mesh {phase.ChunkMeshBuildAverageMs:0.00}/{phase.ChunkMeshBuildSamples} · queue {phase.ChunkMeshQueueAverageMs:0.00}/{phase.ChunkMeshQueueSamples} · visibility {phase.ChunkVisibilityAverageMs:0.00}/{phase.ChunkVisibilitySamples} · grid {phase.GridPreparationAverageMs:0.00}/{phase.GridPreparationSamples}");
        lines.Add($"Dispatcher INPUT-priority wait avg/max/samples: {report.DispatcherQueueWait.AverageMilliseconds:0.00}/{report.DispatcherQueueWait.MaximumMilliseconds:0.00} ms/{report.DispatcherQueueWait.Samples}");
        lines.Add($"Dispatcher BACKGROUND-priority wait avg/max/samples: {report.BackgroundDispatcherQueueWait.AverageMilliseconds:0.00}/{report.BackgroundDispatcherQueueWait.MaximumMilliseconds:0.00} ms/{report.BackgroundDispatcherQueueWait.Samples}");
        foreach (DispatcherPriorityLatencySummary priority in report.DispatcherPriorities.Priorities)
            lines.Add($"Dispatcher {priority.Priority} queue wait ms min/avg/p50/p95/max: {priority.MinimumMilliseconds:0.00}/{priority.AverageMilliseconds:0.00}/{priority.P50Milliseconds:0.00}/{priority.P95Milliseconds:0.00}/{priority.MaximumMilliseconds:0.00} · samples {priority.Samples} · skipped {priority.SkippedSamples}");
        lines.Add($"WPF callback full benchmark avg/max/samples: {phase.WpfCallbackAverageMs:0.00}/{phase.WpfCallbackMaximumMs:0.00} ms/{phase.WpfCallbackSamples}");
        lines.Add($"UI/render latest-window avg ms/samples: WPF {phase.WpfCallbackAverageMs:0.00}/{phase.WpfCallbackSamples} · dispatcher queue wait {phase.DispatcherLatenessAverageMs:0.00}/{phase.DispatcherProbeSamples} · snapshot {phase.RenderSnapshotPreparationAverageMs:0.00}/{phase.RenderSnapshotPreparationSamples}");
        if (report.ResourceSamples.Count > 0)
        {
            var samples = report.ResourceSamples;
            lines.Add($"Resources ({samples.Count} samples): app CPU avg/max {samples.Average(x => x.ProcessCpuPercentOfMachine):0.0}/{samples.Max(x => x.ProcessCpuPercentOfMachine):0.0}% · system CPU {samples.Average(x => x.SystemCpuPercent):0.0}/{samples.Max(x => x.SystemCpuPercent):0.0}%");
            lines.Add($"RAM: working set peak {FormatResourceBytes((ulong)Math.Max(0, samples.Max(x => x.ProcessWorkingSetBytes)))} · private {FormatResourceBytes((ulong)Math.Max(0, samples.Max(x => x.ProcessPrivateBytes)))} · managed heap {FormatResourceBytes((ulong)Math.Max(0, samples.Max(x => x.ManagedHeapBytes)))}");
            double gpuPeak = samples.Max(x => x.ProcessGpuPeakEnginePercent);
            ulong vramPeak = samples.Max(x => x.ProcessDedicatedGpuBytes);
            ulong sharedGpuPeak = samples.Max(x => x.ProcessSharedGpuBytes);
            lines.Add($"GPU: process engine peak {(gpuPeak > 0 ? $"{gpuPeak:0}%" : "N/A")} · dedicated VRAM peak {(vramPeak > 0 ? FormatResourceBytes(vramPeak) : "N/A")} · shared GPU peak {(sharedGpuPeak > 0 ? FormatResourceBytes(sharedGpuPeak) : "N/A")}");
            lines.Add($"System RAM load max {samples.Max(x => x.SystemMemoryLoadPercent)}%");
        }
        else
            lines.Add("Resource sampling: no complete one-second sample was captured.");
        lines.Add($"Audio: {report.Audio.ActiveVoices}/{report.Audio.MaximumVoices} voices · callbacks {report.Audio.OutputCallbacks:N0} · avg/max {report.Audio.AverageCallbackMilliseconds:0.000}/{report.Audio.MaximumCallbackMilliseconds:0.000} ms");
        lines.Add("Frame intervals are renderer submission intervals, not monitor scan-out. The benchmark forces one viewport invalidation per WPF composition tick.");
        lines.Add("Dispatcher latency is sampled every 250 ms at Render, Input, Normal, Background, and ContextIdle priorities. Each priority has an independent in-flight guard, so a starved low-priority callback cannot block higher-priority sampling. Percentiles cover the full benchmark capture; skipped counts mean the prior callback was still pending.");
        lines.Add("Per-stage RAM cannot be separated by the OS; resource samples show whole-app usage. GPU timing/counters depend on driver support.");
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatBenchmarkGpu(double milliseconds) => milliseconds > 0 ? $"{milliseconds:0.00} ms" : "N/A";

    private static double Average(IReadOnlyList<double> values) => values.Count == 0 ? 0 : values.Sum() / values.Count;

    private static double Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return 0;
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        int index = Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    private static List<CpuBenchmarkResult> RunCpuBenchmarkSuite(
        IReadOnlyDictionary<string, int> layerBases, IReadOnlyList<BlockDefinition> blocks,
        bool greedy, bool faceCull, bool ao, bool sunlight, CancellationToken cancellationToken)
    {
        var results = new List<CpuBenchmarkResult>();
        string blockId = layerBases.Keys.FirstOrDefault() ?? "grass_block";
        var cells = new List<BlockCellSnapshot>(1728);
        var localOccupancy = new byte[18 * 18 * 18];
        for (int z = 2; z < 14; z++)
        for (int y = 2; y < 14; y++)
        for (int x = 2; x < 14; x++)
        {
            bool keep = ((x * 13 + y * 7 + z * 3) % 11) != 0;
            if (!keep) continue;
            cells.Add(new BlockCellSnapshot(new Cell(x, y, z), blockId));
            localOccupancy[(x + 1) + 18 * ((y + 1) + 18 * (z + 1))] = 1;
        }
        var sunlightData = new byte[64 * 64 * 64];
        var sunlightSnapshot = new SunlightOccupancySnapshot(sunlightData, -20, 0, -20, 64, 64, 64);
        var key = new RenderChunkKey(0, 0, 0);

        cancellationToken.ThrowIfCancellationRequested();
        results.Add(MeasureMeshVariant("Mesh: current settings", key, cells, localOccupancy, sunlightSnapshot,
            layerBases, greedy, faceCull, ao, sunlight, cancellationToken));
        results.Add(MeasureMeshVariant("Mesh: greedy meshing off", key, cells, localOccupancy, sunlightSnapshot,
            layerBases, false, faceCull, ao, sunlight, cancellationToken));
        results.Add(MeasureMeshVariant("Mesh: hidden-face culling off", key, cells, localOccupancy, sunlightSnapshot,
            layerBases, greedy, false, ao, sunlight, cancellationToken));
        results.Add(MeasureMeshVariant("Mesh: ambient occlusion off", key, cells, localOccupancy, sunlightSnapshot,
            layerBases, greedy, faceCull, false, sunlight, cancellationToken));
        results.Add(MeasureMeshVariant("Mesh: sunlight shading off", key, cells, localOccupancy, sunlightSnapshot,
            layerBases, greedy, faceCull, ao, false, cancellationToken));

        foreach (string profile in new[] { "solid", "hollow-shell", "sparse", "dense" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var profileCells = new List<BlockCellSnapshot>(1728);
            var profileOccupancy = new byte[18 * 18 * 18];
            for (int z = 2; z < 14; z++)
            for (int y = 2; y < 14; y++)
            for (int x = 2; x < 14; x++)
            {
                bool boundary = x is 2 or 13 || y is 2 or 13 || z is 2 or 13;
                int hash = (x * 13 + y * 7 + z * 3) % 11;
                bool include = profile switch { "solid" => true, "hollow-shell" => boundary, "sparse" => hash == 0 || hash == 3, _ => hash != 0 };
                if (!include) continue;
                profileCells.Add(new BlockCellSnapshot(new Cell(x, y, z), blockId));
                profileOccupancy[(x + 1) + 18 * ((y + 1) + 18 * (z + 1))] = 1;
            }
            results.Add(MeasureMeshVariant("Mesh profile: " + profile, key, profileCells, profileOccupancy, sunlightSnapshot, layerBases, greedy, faceCull, ao, sunlight, cancellationToken));
        }
        results.Add(MeasureSyntheticBlockEditBenchmark(cancellationToken));
        foreach (RleStorageDiagnosticResult diagnostic in RleVoxelStorageDiagnostics.RunAll(cancellationToken))
            results.Add(new CpuBenchmarkResult(diagnostic.Name, diagnostic.AverageMilliseconds,
                diagnostic.AverageAllocatedBytes, diagnostic.OutputCount, diagnostic.Iterations, diagnostic.OutputLabel));
        results.Add(RunRleDictionaryCompatibilityDiagnostic(blocks, cancellationToken));

        cancellationToken.ThrowIfCancellationRequested();
        for (int detail = 0; detail <= 2; detail++)
        {
            long totalTicks = 0;
            long totalAllocated = 0;
            int vertices = 0;
            const int iterations = 4;
            for (int i = 0; i < iterations + 1; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                GridGeometryResult grid = RenderPreparationWorker.RunBenchmarkGrid(0, 0, 384, detail);
                long ticks = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                if (i > 0)
                {
                    totalTicks += ticks;
                    totalAllocated += allocated;
                    vertices = grid.Vertices.Length / 7;
                }
            }
            results.Add(new CpuBenchmarkResult($"Grid generation: detail {detail + 1}",
                totalTicks * 1000.0 / Stopwatch.Frequency / iterations,
                totalAllocated / iterations, vertices, iterations));
        }
        return results;
    }

    private List<CpuBenchmarkResult> RunGuiDiagnosticSuite()
    {
        var results = new List<CpuBenchmarkResult>();
        string originalTab = _activeTab;
        string[] tabs = ["blocks", "brush", "selection", "structures", "waypoints", "settings", "export", "keybinds"];
        try
        {
            const int iterations = 5;
            long ticks = 0, allocated = 0;
            int visualNodes = 0;
            for (int iteration = 0; iteration < iterations; iteration++)
            {
                long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                foreach (string tab in tabs)
                {
                    SwitchTab(tab);
                    UpdateLayout();
                    Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                }
                // Repeat the complete tab cycle to exercise visibility, layout, and
                // visual-tree churn rather than merely assigning the last tab once.
                visualNodes = CountVisualNodes(this);
                ticks += Stopwatch.GetTimestamp() - start;
                allocated += GC.GetAllocatedBytesForCurrentThread() - allocationStart;
            }
            results.Add(new CpuBenchmarkResult("GUI: tab switching + WPF layout", ticks * 1000.0 / Stopwatch.Frequency / iterations, allocated / iterations, visualNodes, iterations));
            results.Add(new CpuBenchmarkResult("GUI: visual tree nodes", 0, 0, visualNodes, 1));
        }
        finally { SwitchTab(originalTab); UpdateLayout(); }
        return results;
    }


    private static CpuBenchmarkResult RunRleDictionaryCompatibilityDiagnostic(
        IReadOnlyList<BlockDefinition> blocks, CancellationToken cancellationToken)
    {
        if (blocks.Count == 0)
            throw new InvalidOperationException("The block registry is empty.");

        long allocatedStart = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var dictionary = new RleVoxelDictionary(blocks);
        BlockDefinition first = blocks[0];
        BlockDefinition second = blocks.Count > 1 ? blocks[1] : first;
        var updates = new List<KeyValuePair<Cell, BlockDefinition>>(512);
        for (int y = 0; y < 4; y++)
        for (int z = -4; z < 4; z++)
        for (int x = -8; x < 8; x++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cell = new Cell(x, y, z);
            updates.Add(new KeyValuePair<Cell, BlockDefinition>(cell, ((x + y + z) & 1) == 0 ? first : second));
        }

        if (dictionary.SetMany(updates) != updates.Count || dictionary.Count != updates.Count)
            throw new InvalidOperationException("RLE adapter batch insertion did not preserve all cells.");
        if (!dictionary.Validate(out string initialError))
            throw new InvalidDataException("RLE adapter validation failed after batch insertion: " + initialError);

        foreach (KeyValuePair<Cell, BlockDefinition> update in updates)
        {
            if (!dictionary.TryGetValue(update.Key, out BlockDefinition found) ||
                !string.Equals(found.Id, update.Value.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("RLE adapter lookup returned a different block.");
        }

        RleVoxelDictionary.Snapshot snapshot = dictionary.CaptureSnapshot();
        Cell[] removed = updates.Take(50).Select(pair => pair.Key).ToArray();
        if (dictionary.RemoveMany(removed) != removed.Length)
            throw new InvalidOperationException("RLE adapter batch removal did not remove the requested cells.");
        if (dictionary.SetVerticalSpan(-35, 33, 100, 200, second) != 200)
            throw new InvalidOperationException("RLE adapter vertical span did not write all cells.");
        dictionary.RestoreSnapshot(snapshot);

        if (dictionary.Count != updates.Count)
            throw new InvalidDataException("RLE adapter snapshot restore returned an incorrect block count.");
        if (!dictionary.Validate(out string restoreError))
            throw new InvalidDataException("RLE adapter snapshot restore failed: " + restoreError);

        var enumerated = new Dictionary<Cell, BlockDefinition>();
        foreach (KeyValuePair<Cell, BlockDefinition> pair in dictionary)
        {
            if (!enumerated.TryAdd(pair.Key, pair.Value))
                throw new InvalidOperationException("RLE adapter enumeration returned a duplicate cell.");
        }
        if (enumerated.Count != updates.Count)
            throw new InvalidOperationException("RLE adapter enumeration count differs from its dictionary count.");

        var copied = new KeyValuePair<Cell, BlockDefinition>[dictionary.Count];
        dictionary.CopyTo(copied, 0);
        var copiedKeys = new Cell[dictionary.Count];
        dictionary.Keys.CopyTo(copiedKeys, 0);
        var copiedValues = new BlockDefinition[dictionary.Count];
        dictionary.Values.CopyTo(copiedValues, 0);

        KeyValuePair<Cell, BlockDefinition>[] partial = updates.Where((_, index) => (index & 1) == 0).ToArray();
        dictionary.ReplaceAll(partial);
        if (dictionary.Count != partial.Length)
            throw new InvalidDataException("RLE adapter replace/load path returned an incorrect block count.");
        if (!dictionary.Validate(out string replaceError))
            throw new InvalidDataException("RLE adapter replace/load path failed: " + replaceError);
        dictionary.ReplaceAll(updates);
        if (dictionary.Count != updates.Count)
            throw new InvalidDataException("RLE adapter final replace did not restore its block count.");
        if (!dictionary.Validate(out string finalError))
            throw new InvalidDataException("RLE adapter final validation failed: " + finalError);

        double elapsedMilliseconds = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedStart;
        return new CpuBenchmarkResult(
            "RLE adapter: batch, replace/load, enumeration, snapshot/restore",
            elapsedMilliseconds, allocatedBytes, dictionary.Count, 1, "blocks");
    }

    private List<CpuBenchmarkResult> RunLiveWorldEditDiagnostic(CancellationToken cancellationToken)
    {
        const int side = 12;
        const int editCount = side * side;
        var results = new List<CpuBenchmarkResult>();
        string originalBrushMode = _brushMode;
        int originalBrushSize = _brushSize;
        string originalBrushShape = _brushShape;
        BlockDefinition originalBlock = SelectedBlock;
        if (!_voxels.Validate(out string originalStorageError))
            throw new InvalidDataException("RLE storage validation failed before live edit test: " + originalStorageError);
        var testCells = new List<Cell>(editCount);
        var placedCells = new List<Cell>(editCount);
        int originalVoxelCount = _voxels.Count;
        try
        {
            _brushMode = "Vanilla";
            _brushSize = 1;
            _brushShape = "Cube";
            // Find an unused, safe patch without overwriting the user's world.
            for (int z = -128; z <= 128 && testCells.Count < editCount; z++)
            for (int x = -128; x <= 128 && testCells.Count < editCount; x++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cell = new Cell(x, 1, z);
                if (CanPlaceCell(cell)) testCells.Add(cell);
            }
            if (testCells.Count != editCount)
                throw new InvalidOperationException("Could not find a safe empty 12x12 test area.");

            _strokeUndoCaptured = false;
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long placeStart = Stopwatch.GetTimestamp();
            foreach (Cell cell in testCells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ApplyPlaceAt(cell, rebuild: false))
                    throw new InvalidOperationException($"Live placement failed at {cell.X},{cell.Y},{cell.Z}.");
                placedCells.Add(cell);
            }
            if (!_voxels.Validate(out string placeStorageError))
                throw new InvalidDataException("RLE storage validation failed after live placement: " + placeStorageError);
            if (_voxels.Count != originalVoxelCount + placedCells.Count)
                throw new InvalidOperationException("Live placement changed an unexpected number of world blocks.");
            if (_pendingRenderCells.Count > 0)
            {
                Cell[] changed = _pendingRenderCells.ToArray();
                _pendingRenderCells.Clear();
                RefreshChunksForCells(changed, immediateBuild: true);
            }
            double placeMs = (Stopwatch.GetTimestamp() - placeStart) * 1000.0 / Stopwatch.Frequency;
            long placeAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            results.Add(new CpuBenchmarkResult("Live edit: place 144 blocks + chunk rebuild", placeMs, placeAllocated, placedCells.Count, 1));

            allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long breakStart = Stopwatch.GetTimestamp();
            foreach (Cell cell in placedCells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ApplyBreakAt(cell, rebuild: false))
                    throw new InvalidOperationException($"Live break failed at {cell.X},{cell.Y},{cell.Z}.");
            }
            if (_pendingRenderCells.Count > 0)
            {
                Cell[] changed = _pendingRenderCells.ToArray();
                _pendingRenderCells.Clear();
                RefreshChunksForCells(changed, immediateBuild: true);
            }
            if (!_voxels.Validate(out string breakStorageError))
                throw new InvalidDataException("RLE storage validation failed after live breaking: " + breakStorageError);
            if (_voxels.Count != originalVoxelCount)
                throw new InvalidOperationException("Live place/break test did not restore the original world block count.");
            double breakMs = (Stopwatch.GetTimestamp() - breakStart) * 1000.0 / Stopwatch.Frequency;
            long breakAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            results.Add(new CpuBenchmarkResult("Live edit: break 144 blocks + chunk rebuild", breakMs, breakAllocated, placedCells.Count, 1));
            results.Add(new CpuBenchmarkResult("Live edit: world restored after place/break", 0, 0,
                placedCells.Count(cell => !_voxels.ContainsKey(cell)), 1));
        }
        finally
        {
            // Safety cleanup if a test is cancelled or fails halfway through.
            foreach (Cell cell in placedCells)
                if (_voxels.ContainsKey(cell)) RemoveVoxel(cell);
            if (_pendingRenderCells.Count > 0)
            {
                Cell[] changed = _pendingRenderCells.ToArray();
                _pendingRenderCells.Clear();
                RefreshChunksForCells(changed, immediateBuild: true);
            }
            _strokeUndoCaptured = false;
            _brushMode = originalBrushMode;
            _brushSize = originalBrushSize;
            _brushShape = originalBrushShape;
            SelectedBlock = originalBlock;
            OpenGlViewport?.InvalidateVisual();
        }
        return results;
    }

    private static int CountVisualNodes(DependencyObject root)
    {
        int count = 1;
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < children; i++) count += CountVisualNodes(VisualTreeHelper.GetChild(root, i));
        return count;
    }

    private static CpuBenchmarkResult MeasureSyntheticBlockEditBenchmark(CancellationToken cancellationToken)
    {
        const int iterations = 5, editCount = 4096;
        long elapsedTicks = 0, allocatedBytes = 0;
        int finalCount = 0;
        for (int iteration = 0; iteration < iterations + 1; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var world = new Dictionary<Cell, string>(editCount);
            long allocationStart = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < editCount; i++) world[new Cell(i % 64, (i / 64) % 32, i / 2048)] = "stone";
            for (int i = 0; i < editCount; i += 2) world.Remove(new Cell(i % 64, (i / 64) % 32, i / 2048));
            for (int i = 0; i < editCount; i += 2) world[new Cell(i % 64, (i / 64) % 32, i / 2048)] = "stone";
            long elapsed = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
            finalCount = world.Count;
            if (iteration > 0) { elapsedTicks += elapsed; allocatedBytes += allocated; }
        }
        return new CpuBenchmarkResult("Blocks: synthetic place/break/replace (4,096)", elapsedTicks * 1000.0 / Stopwatch.Frequency / iterations, allocatedBytes / iterations, finalCount, iterations);
    }
    private static CpuBenchmarkResult MeasureMeshVariant(string name, RenderChunkKey key,
        List<BlockCellSnapshot> sourceCells, byte[] occupancy, SunlightOccupancySnapshot sunlightSnapshot,
        IReadOnlyDictionary<string, int> layerBases, bool greedy, bool faceCull, bool ao, bool sunlight,
        CancellationToken cancellationToken)
    {
        BlockCellSnapshot[] cells = sourceCells.ToArray();
        const int iterations = 5;
        long totalTicks = 0;
        long totalAllocated = 0;
        int vertices = 0;
        for (int i = 0; i < iterations + 1; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long allocStart = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            PackedVoxelVertex[] output = BuildGreedyChunkVertices(key, cells, occupancy, sunlightSnapshot,
                layerBases, greedy, faceCull, ao, sunlight,
                PackedVoxelVertexBuilder.GetRegionLocalOffset(key.X),
                PackedVoxelVertexBuilder.GetRegionLocalOffset(key.Y),
                PackedVoxelVertexBuilder.GetRegionLocalOffset(key.Z), cancellationToken);
            long ticks = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocStart;
            if (i > 0)
            {
                totalTicks += ticks;
                totalAllocated += allocated;
                vertices = output.Length;
            }
        }
        return new CpuBenchmarkResult(name, totalTicks * 1000.0 / Stopwatch.Frequency / iterations,
            totalAllocated / iterations, vertices, iterations);
    }
}
