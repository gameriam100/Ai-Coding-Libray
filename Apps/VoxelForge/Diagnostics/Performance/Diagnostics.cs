using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void RecordFpsFrame()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previousFrame = Interlocked.Read(ref _lastSuccessfulRenderTimestamp);
        bool resumedAfterIdle = previousFrame > 0 &&
            now - previousFrame > (long)(1.5 * System.Diagnostics.Stopwatch.Frequency);
        Interlocked.Exchange(ref _lastSuccessfulRenderTimestamp, now);
        if (_fpsWindowStartTimestamp == 0 || resumedAfterIdle)
        {
            _fpsWindowStartTimestamp = now;
            _fpsFrameCount = 0;
            _measuredFps = 0;
        }
        _fpsFrameCount++;
        double elapsed = (now - _fpsWindowStartTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (elapsed >= 0.5)
        {
            _measuredFps = _fpsFrameCount / Math.Max(0.001, elapsed);
            _fpsFrameCount = 0;
            _fpsWindowStartTimestamp = now;
        }
        long previousHudUpdate = Interlocked.Read(ref _lastDiagnosticsHudUpdateTimestamp);
        if (previousHudUpdate == 0 || now - previousHudUpdate >= System.Diagnostics.Stopwatch.Frequency / 4)
        {
            Interlocked.Exchange(ref _lastDiagnosticsHudUpdateTimestamp, now);
            UpdateDiagnosticsHud(_systemResourceMonitor?.Latest);
        }
    }

    private void OnPerformancePhaseWindowCompleted(PerformancePhaseSnapshot phaseWindow)
    {
        _lastPerformancePhaseWindow = phaseWindow;
        if (_benchmarkRunning || !_adaptiveMeshWorkersEnabled) return;
        _lastPerformancePhaseWindowUtc = DateTime.UtcNow;
        bool backlog = _chunkBuildQueueDirty || _urgentChunkBuilds.Count > 0;
        CpuWorkerAdjustment adjustment = _cpuWorkerScheduler.Evaluate(
            phaseWindow, backlog, Volatile.Read(ref _activeChunkBuildJobs), _isInteractive);
        if (!adjustment.Changed) return;

        _chunkBuildQueueDirty = true;
        if (_openGlAvailable && !_renderShutdown.IsCancellationRequested)
            UpdateChunkVisibility();
    }

    private void RecordRenderDiagnostics()
    {
        RenderFrameMetrics metrics = _renderBackend.LastFrameMetrics;
        _performancePhases.RecordRenderFrame(metrics.FrameCallbackIntervalMilliseconds, metrics.CpuMilliseconds);
        _performanceDiagnostics.Record(metrics, true, true, true, true, true);
    }


    private void ResourceMetricsTimer_Tick(object? sender, EventArgs e)
    {
        if (!_benchmarkRunning) return;
        SystemResourceSnapshot? sample = _systemResourceMonitor?.Latest;
        if (sample is null) return;
        if (_benchmarkResourceSamples.Count == 0 ||
            _benchmarkResourceSamples[^1].TimestampUtc != sample.TimestampUtc)
            _benchmarkResourceSamples.Add(sample);
        UpdateDiagnosticsHud(sample);
        if (!string.IsNullOrWhiteSpace(sample.GpuCounterStatus) &&
            !sample.GpuCounterStatus.StartsWith("Windows GPU Engine", StringComparison.Ordinal))
            BenchmarkStatusText.ToolTip = sample.GpuCounterStatus;
    }

    private void UpdateDiagnosticsHud(SystemResourceSnapshot? sample)
    {
        RenderFrameMetrics render = _renderBackend.LastFrameMetrics;
        long lastFrame = Interlocked.Read(ref _lastSuccessfulRenderTimestamp);
        bool idle = lastFrame == 0 || System.Diagnostics.Stopwatch.GetTimestamp() - lastFrame >
            (long)(1.5 * System.Diagnostics.Stopwatch.Frequency);
        double frameMs = idle ? 0 : render.FrameCallbackIntervalMilliseconds;
        string fpsText = idle ? "Idle" : _measuredFps > 0 ? $"{_measuredFps:0} FPS" : "Measuring";
        string cpu = sample is null ? "CPU —" : $"CPU {sample.ProcessCpuPercentOfMachine:0}%";
        string gpu = sample is null ? "GPU —" : sample.ProcessGpuPeakEnginePercent > 0
            ? $"GPU {sample.ProcessGpuPeakEnginePercent:0}%" : "GPU N/A";
        string ram = sample is null ? "RAM —" : $"RAM {FormatResourceBytes(sample.ProcessWorkingSetBytes)}";
        string nextText = idle
            ? $"{fpsText}  ·  {cpu}  ·  {gpu}  ·  {ram}"
            : $"{fpsText}  ·  {frameMs:0.0} ms  ·  {cpu}  ·  {gpu}  ·  {ram}";
        if (!string.Equals(DiagnosticsHudText.Text, nextText, StringComparison.Ordinal))
            DiagnosticsHudText.Text = nextText;
    }

    private static string FormatEngineUsage(IReadOnlyDictionary<string, double> engines) => engines.Count == 0
        ? "no engine samples"
        : string.Join(", ", engines.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key} {pair.Value:0}%"));

    private static string FormatResourceBytes(long bytes) => FormatResourceBytes((ulong)Math.Max(0, bytes));

    private static string FormatResourceBytes(ulong bytes)
    {
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < ResourceByteUnits.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.0} {ResourceByteUnits[unit]}";
    }

    private static string FormatResourceRate(double bytesPerSecond)
    {
        if (!double.IsFinite(bytesPerSecond) || bytesPerSecond <= 0) return "0 B/s";
        double bounded = Math.Clamp(bytesPerSecond, 0.0, (double)ulong.MaxValue);
        ulong bytes = bounded >= (double)ulong.MaxValue ? ulong.MaxValue : (ulong)bounded;
        return $"{FormatResourceBytes(bytes)}/s";
    }

    private object CreatePerformanceReport()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        SystemResourceSnapshot? resourceSample = _lastBenchmarkResourceSnapshot ?? _systemResourceMonitor?.Latest;
        AudioEngineDiagnostics audioDiagnostics = _positionalAudio?.GetDiagnostics() ?? new AudioEngineDiagnostics(0, 24, 0, 0, 0, 0, 0, 0);
        bool benchmarkPhaseAvailable = _lastBenchmarkReport is not null;
        PerformancePhaseSnapshot latestPhase = _lastBenchmarkReport?.InGamePhases ?? _lastPerformancePhaseWindow;
        DateTime phaseCapturedAtUtc = _lastBenchmarkReport?.CapturedAtUtc ?? _lastPerformancePhaseWindowUtc;
        return new
        {
            ReportSchema = "VoxelForge.PerformanceReport.v8",
            CapturedAtUtc = DateTime.UtcNow,
            ApplicationVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            Build = new
            {
                Configuration = "Release",
                TargetFramework = ".NET 10 Windows",
                ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                OperatingSystemArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                OperatingSystem = Environment.OSVersion.ToString(),
                FrameworkDescription = RuntimeInformation.FrameworkDescription,
                LogicalProcessors = Environment.ProcessorCount,
                ProcessId = process.Id,
                ProcessName = process.ProcessName,
                WorkingSetBytes = process.WorkingSet64,
                PrivateMemoryBytes = process.PrivateMemorySize64,
                VirtualMemoryBytes = process.VirtualMemorySize64,
                ThreadCount = process.Threads.Count,
                HandleCount = process.HandleCount,
                ProcessCpuTimeMilliseconds = process.TotalProcessorTime.TotalMilliseconds,
                ManagedHeapBytes = GC.GetTotalMemory(false),
                Gen0Collections = GC.CollectionCount(0),
                Gen1Collections = GC.CollectionCount(1),
                Gen2Collections = GC.CollectionCount(2),
                ThreadPoolThreads = ThreadPool.ThreadCount,
                ThreadPoolCompletedWorkItems = ThreadPool.CompletedWorkItemCount,
                ThreadPoolPendingWorkItems = ThreadPool.PendingWorkItemCount
            },
            Cpu = new
            {
                CpuHardware.ProcessorName,
                CpuHardware.ProcessorVendor,
                CpuHardware.ProcessArchitecture,
                CpuHardware.OperatingSystemArchitecture,
                CpuHardware.LogicalProcessorCount,
                CpuHardware.TotalPhysicalMemoryBytes,
                CpuHardware.RuntimeMemoryBudgetBytes,
                CpuHardware.RecommendedMeshWorkers,
                CpuHardware.MaximumSafeMeshWorkers,
                CpuHardware.SimdSummary
            },
            ResourceUsage = new
            {
                SamplingIntervalMilliseconds = 1000,
                SamplingActiveOnlyDuringBenchmark = _benchmarkRunning || benchmarkPhaseAvailable,
                FrameTimingSource = "Stopwatch interval between successful OpenGL render submissions; not physical display scan-out. HUD text refresh is throttled to 4 Hz to avoid WPF layout churn.",
                Latest = resourceSample,
                GpuCountersEnabled = true,
                Notes = new[]
                {
                    "System CPU is calculated from Windows kernel/user/idle times.",
                    "VoxelForge CPU is normalized to total logical processor capacity; core-equivalent CPU can exceed 100% when multiple threads are busy.",
                    "GPU engine values come from Windows PDH GPU Engine counters. Per-engine values show the busiest instance in that engine class, not additive total GPU utilization.",
                    "GPU Adapter Memory counters provide system dedicated/shared memory usage; GPU Process Memory counters provide VoxelForge dedicated/shared usage. Driver counter availability varies; unavailable values are not reported as zero usage.",
                    "GPU engine values are driver-reported workload estimates; they are not the same as OpenGL GPU timer-query frame time.",
                    "Process read/write rates and operation rates are Windows process I/O transfer counters; they include file and device I/O and are not disk-only rates.",
                    "Subsystem CPU millisecond estimates overlap when work runs concurrently and should not be added as if they were exclusive CPU percentages.",
                    "Renderer pass timings are CPU submission timings. GPU timer-query timing covers the renderer's measured GPU command range when explicitly enabled."
                }
            },
            InGameSubsystemUsage = new
            {
                CapturedAtUtc = phaseCapturedAtUtc,
                PhaseWindow = latestPhase,
                EstimatedSubsystemCpuMillisecondsInWindow = new
                {
                    Simulation = latestPhase.SimulationAverageMs * latestPhase.SimulationSamples,
                    ChunkMeshBuild = latestPhase.ChunkMeshBuildAverageMs * latestPhase.ChunkMeshBuildSamples,
                    GridPreparation = latestPhase.GridPreparationAverageMs * latestPhase.GridPreparationSamples,
                    ChunkVisibility = latestPhase.ChunkVisibilityAverageMs * latestPhase.ChunkVisibilitySamples,
                    RenderSnapshotPreparation = latestPhase.RenderSnapshotPreparationAverageMs * latestPhase.RenderSnapshotPreparationSamples,
                    Renderer = latestPhase.CpuRenderAverageMs * latestPhase.CpuRenderSamples,
                    WpfCallbacks = latestPhase.WpfCallbackAverageMs * latestPhase.WpfCallbackSamples,
                    CameraUpdates = latestPhase.CameraUpdateAverageMs * latestPhase.CameraUpdateSamples,
                    Editing = latestPhase.EditTickAverageMs * latestPhase.EditTickSamples,
                    ParticleUpdates = latestPhase.ParticleTickAverageMs * latestPhase.ParticleTickSamples
                },
                Renderer = _renderBackend.LastFrameMetrics,
                ChunkCulling = new
                {
                    CandidateChunks = _renderBackend.LastChunkCandidateCount,
                    ResidentMeshesTested = _renderBackend.LastChunkResidentTestCount,
                    DistanceRejected = _renderBackend.LastChunkDistanceRejectedCount,
                    FrustumRejected = _renderBackend.LastChunkFrustumRejectedCount,
                    DrawSubmissions = _renderBackend.LastChunkDrawSubmissionCount
                },
                ChunkMeshBuffers = new
                {
                    Indexed = true,
                    IndexFormat = "UInt32",
                    ResidentMeshes = _renderBackend.ResidentChunkMeshCount,
                    ResidentVertices = _renderBackend.ResidentChunkVertexCount,
                    ResidentIndices = _renderBackend.ResidentChunkIndexCount,
                    AllocatedVertexRangeBytes = _renderBackend.ResidentChunkVertexBufferBytes,
                    AllocatedIndexRangeBytes = _renderBackend.ResidentChunkIndexBufferBytes,
                    SharedVertexBufferCapacityBytes = _renderBackend.SharedChunkVertexBufferCapacityBytes,
                    SharedIndexBufferCapacityBytes = _renderBackend.SharedChunkIndexBufferCapacityBytes,
                    VertexStrideBytes = PackedVoxelVertexBuilder.Stride,
                    PreviousFloatVertexStrideBytes = IndexedChunkMeshBuilder.FloatsPerVertex * sizeof(float),
                    UnindexedEquivalentVertexDataBytes =
                        _renderBackend.ResidentChunkIndexCount * IndexedChunkMeshBuilder.FloatsPerVertex * sizeof(float)
                },
                ChunkStreaming = new
                {
                    ActiveMeshBuildJobs = Volatile.Read(ref _activeChunkBuildJobs),
                    PendingChunkUploads = _renderBackend.PendingChunkUploadCount,
                    UrgentChunkBuilds = _urgentChunkBuilds.Count,
                    DirtyChunks = _chunkDirtySince.Count,
                    KnownChunkMeshes = _chunkMeshesKnown.Count,
                    GridPreparationRequests = _renderBackend.GridPreparationRequestCount,
                    GridBufferUploads = _renderBackend.GridBufferUploadCount,
                    ChunkVisibilityAverageMs = latestPhase.ChunkVisibilityAverageMs,
                    ChunkVisibilityMaximumMs = latestPhase.ChunkVisibilityMaximumMs,
                    ChunkVisibilitySamples = latestPhase.ChunkVisibilitySamples
                },
                Audio = audioDiagnostics,
                Autosave = new { Dirty = _autosaveDirty, InProgress = _autosaveInProgress },
                ThreadPool = new
                {
                    ThreadCount = ThreadPool.ThreadCount,
                    PendingWorkItems = ThreadPool.PendingWorkItemCount,
                    CompletedWorkItems = ThreadPool.CompletedWorkItemCount
                }
            },
            Runtime = new
            {
                InteractiveMode = _isInteractive,
                InteractiveMenuOpen = _interactiveMenuOpen,
                MovementTimerRunning = _movementTimerRunning,
                DisplayedFpsCounter = Interlocked.Read(ref _lastSuccessfulRenderTimestamp) == 0 ||
                    System.Diagnostics.Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastSuccessfulRenderTimestamp) > (long)(1.5 * System.Diagnostics.Stopwatch.Frequency)
                    ? "Idle" : $"{_measuredFps:0} FPS",
                FrameTimingSource = "Stopwatch interval between successful OpenGL render submissions; not physical display scan-out. HUD text refresh is throttled to 4 Hz to avoid WPF layout churn.",
                Viewport = new
                {
                    LogicalWidth = OpenGlViewport.ActualWidth,
                    LogicalHeight = OpenGlViewport.ActualHeight,
                    PixelWidth = (int)Math.Round(OpenGlViewport.ActualWidth * VisualTreeHelper.GetDpi(OpenGlViewport).DpiScaleX),
                    PixelHeight = (int)Math.Round(OpenGlViewport.ActualHeight * VisualTreeHelper.GetDpi(OpenGlViewport).DpiScaleY),
                    DpiScaleX = VisualTreeHelper.GetDpi(OpenGlViewport).DpiScaleX,
                    DpiScaleY = VisualTreeHelper.GetDpi(OpenGlViewport).DpiScaleY,
                    RenderResolutionScale = _renderResolutionScale,
                    MainWindowWidth = ActualWidth,
                    MainWindowHeight = ActualHeight
                },
                TwoDimensionalMode = _twoDMode,
                NoClip = _noClip,
                World = new
                {
                    HorizontalExtent = "Infinite X/Z (integer coordinate safety limit)",
                    VerticalExtent = $"0–{WorldHeight - 1}",
                    FullBlockCount = _voxels.Count,
                    MicroBlockCount = _smallVoxels.Count,
                    PopulatedChunkCount = _cellsByChunk.Count,
                    PopulatedMicroChunkCount = _smallCellsByChunk.Count
                },
                Camera = new
                {
                    Eye = new[] { _cameraEye.X, _cameraEye.Y, _cameraEye.Z },
                    Focus = new[] { _focus.X, _focus.Y, _focus.Z },
                    YawRadians = _yaw,
                    PitchRadians = _pitch,
                    OrbitDistance = _distance,
                    FieldOfViewDegrees = _fieldOfView
                },
                ChunkStreaming = new
                {
                    RequestedRenderDistanceBlocks = _renderDistanceBlocks,
                    RenderDistanceBlocks = EffectiveRenderDistanceBlocks,
                    RenderDistanceChunks,
                    QueueDirty = _chunkBuildQueueDirty,
                    ActiveMeshBuildJobs = Volatile.Read(ref _activeChunkBuildJobs),
                    MaximumMeshBuildJobs = MaximumConcurrentChunkBuildJobs,
                    PendingChunkUploads = _renderBackend.PendingChunkUploadCount,
                    UrgentChunkBuilds = _urgentChunkBuilds.Count,
                    CanceledChunkBuilds = _chunkBuildCancellations.Count,
                    KnownChunkMeshes = _chunkMeshesKnown.Count,
                    DirtyChunks = _chunkDirtySince.Count,
                    MaxChunkLoadsInFlight = MemoryBudget.MaxLoadsInFlight,
                    ChunkStreamDelayMilliseconds
                },
                CpuWorkerScheduling = _cpuWorkerScheduler.CreateReport(),
                Render = new
                {
                    Api = _renderBackend.ApiName,
                    Calls = _renderCoordinator.RenderCalls,
                    SnapshotSequence = _renderCoordinator.PublishedSequence,
                    SnapshotAgeMicroseconds = _renderCoordinator.LastSnapshotAgeMicroseconds,
                    GridPreparationRequests = _renderBackend.GridPreparationRequestCount,
                    GridBufferUploads = _renderBackend.GridBufferUploadCount,
                    FramebufferBindingRefreshes = _renderBackend.PresentationFramebufferQueryCount,
                    LastFrame = _renderBackend.LastFrameMetrics
                }
            },
            Graphics = new
            {
                RenderContextOwnerThreadId = _renderCoordinator.ContextOwnerThreadId,
                GraphicsShutdownRequested = _renderCoordinator.GraphicsShutdownRequested,
                GraphicsResourcesReleasedOnContextThread = _renderCoordinator.GraphicsResourcesReleased,
                Api = _renderBackend.ApiName,
                Vendor = _renderBackend.GpuVendor,
                Renderer = _renderBackend.GpuRenderer,
                Version = _renderBackend.GraphicsApiVersion,
                CapabilitiesSummary = _renderBackend.GraphicsCapabilitiesSummary,
                _renderBackend.MaximumTextureSize,
                _renderBackend.MaximumSamples,
                _renderBackend.MaximumRenderbufferSize,
                _renderBackend.MaximumVertexAttributes,
                _renderBackend.OpenGlMajorVersion,
                _renderBackend.OpenGlMinorVersion,
                _renderBackend.ActiveSamples,
                _renderBackend.ShadingLanguageVersion,
                _renderBackend.IsCoreProfile,
                _renderBackend.SupportsRequiredOpenGl,
                _renderBackend.IsSoftwareRenderer,
                GpuTimerQueriesStatus = !_renderBackend.GpuTimerQueriesInitialized
                    ? (_benchmarkRunning ? "Initializing during benchmark" : "Not initialized until benchmark")
                    : _renderBackend.GpuTimerQueriesSupported ? "Available" : "Unavailable"
            },
            Settings = new
            {
                VSync = _verticalSyncEnabled,
                FrameRateLimit = _maxFrameRate,
                RequestedRenderDistance = _renderDistanceBlocks,
                RenderDistance = EffectiveRenderDistanceBlocks,
                RenderResolutionScale = _renderResolutionScale,
                RenderTests = new { _renderSkyEnabled, _renderVoidEnabled, _renderFloorEnabled, _renderGridEnabled, _renderChunksEnabled,
                    _chunkFrustumCullingEnabled, _gridRegionCacheEnabled, _greedyMeshingEnabled,
                    _blockFaceCullingEnabled, _blockAmbientOcclusionEnabled, _blockSunlightShadingEnabled, _blockAtmosphericFadeEnabled,
                    _pixelCrispUpscalingEnabled, _nearestBlockTexturesEnabled, _renderParticlesEnabled, _renderEditorOverlaysEnabled, _adaptiveMeshWorkersEnabled,
                    _emergencyFallbackEnabled, _ramLimitGb },
                GridVisible = _showEditorGrid,
                GridDetail = _gridDetail,
                AntiAliasingSamples = _antiAliasingSamples,
                DiagnosticCollection = new
                {
                    DetailedSamples = true, WorkerDetails = true, WpfAndCameraDetails = true,
                    GpuTiming = true, MemoryAndGcDetails = true, SystemGpuResourceCounters = true,
                    InGameSubsystemDetails = true, CollectionActive = _benchmarkRunning
                }
            },
            EmergencyFallback = new
            {
                Active = _emergencyQualityFallbackActive,
                _emergencyPerformanceGuard.ActivationReason,
                RuntimeOnly = true
            },
            Benchmark = _lastBenchmarkReport,
            LastBenchmarkResourceSample = _lastBenchmarkResourceSnapshot,
            Measurements = _performanceDiagnostics.CreateExportData(),
            MeasurementNotes = new[]
            {
                "Render callback rate is based on completed GLWpfControl render callbacks, not physical monitor scan-out.",
                "CPU renderer time excludes WPF composition and physical display presentation waits.",
                "GPU timing is captured during the benchmark using asynchronous OpenGL timer queries; readings are driver-dependent and queries can add small overhead.",
                "Detailed frame, worker, camera/UI, GPU, and memory measurements are collected during the explicit benchmark run; they are not polled continuously during normal use.",
                "Subsystem CPU millisecond totals are measured work durations and can overlap when worker threads run in parallel; do not sum them as wall-clock frame time.",
                "The copied report includes system and VoxelForge CPU, RAM, GPU-engine and GPU-memory samples, process I/O, thread/handle counts, audio mixer metrics, renderer metrics, and per-subsystem timings.",
                "The sky is rendered as a static cube centered at the world origin with a rotation-only view matrix. Camera/player translation is deliberately omitted, and the sky is written at far depth so it cannot clip foreground geometry.",
                "The in-game benchmark isolates render passes using the current world, then runs synthetic grid and block-mesh CPU tests. Synthetic CPU results are not measurements of the current world's total mesh workload.",
                "Grid and floor geometry are generated around the player or build focus within render distance plus a cache margin; orbit rotation alone does not move this anchor. They regenerate when the anchor crosses a cache region or related settings change."
            }
        };
    }

    private string BuildCompactDiagnosticsReport()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        RenderFrameMetrics frame = _renderBackend.LastFrameMetrics;
        SystemResourceSnapshot? sample = _lastBenchmarkResourceSnapshot ?? _systemResourceMonitor?.Latest;

        string applicationVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        var lines = new List<string>
        {
            "VOXELFORGE DIAGNOSTICS (COMPACT)",
            $"Captured: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
            $"Version: {applicationVersion} | OS: {RuntimeInformation.OSDescription}",
            $"CPU: {CpuHardware.ProcessorName} | {Environment.ProcessorCount} logical processors",
            $"GPU: {_renderBackend.GpuVendor} {_renderBackend.GpuRenderer} | {_renderBackend.ApiName}",
            $"World: {_voxels.Count:N0} blocks | {_cellsByChunk.Count:N0} populated chunks | render distance {EffectiveRenderDistanceBlocks} blocks ({RenderDistanceChunks} chunks)",
            $"Viewport: {OpenGlViewport.ActualWidth:0} x {OpenGlViewport.ActualHeight:0} | refresh {_displayRefreshRate} Hz | rolling FPS {_measuredFps:0} | last callback {frame.FrameCallbackIntervalMilliseconds:0.00} ms | render CPU {frame.CpuMilliseconds:0.00} ms",
            $"Settings: VSync={_verticalSyncEnabled} | FPS cap={_maxFrameRate} | scale={_renderResolutionScale:0.00} | frustum-cull={_chunkFrustumCullingEnabled} | greedy={_greedyMeshingEnabled} | face-cull={_blockFaceCullingEnabled} | AO={_blockAmbientOcclusionEnabled} | sunlight={_blockSunlightShadingEnabled}",
            $"Chunk meshes: {_renderBackend.ResidentChunkMeshCount:N0} | packed vertices {PackedVoxelVertexBuilder.Stride} B (44 B float) | chunk culling: candidates {_renderBackend.LastChunkCandidateCount:N0} | resident tested {_renderBackend.LastChunkResidentTestCount:N0} | distance rejected {_renderBackend.LastChunkDistanceRejectedCount:N0} | frustum rejected {_renderBackend.LastChunkFrustumRejectedCount:N0} | draw submissions {_renderBackend.LastChunkDrawSubmissionCount:N0}",
            $"Memory: working set {FormatResourceBytes(process.WorkingSet64)} | private {FormatResourceBytes(process.PrivateMemorySize64)} | managed {FormatResourceBytes(GC.GetTotalMemory(false))} | threads {process.Threads.Count}"
        };

        if (sample is { } resources)
        {
            string gpu = resources.ProcessGpuPeakEnginePercent > 0
                ? $"{resources.ProcessGpuPeakEnginePercent:0.0}%"
                : "N/A";
            lines.Add($"Usage: app CPU {resources.ProcessCpuPercentOfMachine:0.0}% | system CPU {resources.SystemCpuPercent:0.0}% | app GPU {gpu} | dedicated VRAM {FormatResourceBytes(resources.ProcessDedicatedGpuBytes)}");
        }
        else
            lines.Add("Usage: live CPU/GPU sample unavailable; run the benchmark to collect resource data.");

        if (_lastBenchmarkReport is { } report)
        {
            lines.Add("");
            lines.Add(BuildBenchmarkSummary(report));
        }
        else
            lines.Add("Benchmark: not run yet. Click Run tests to collect performance results.");

        lines.Add("");
        lines.Add("Full raw samples and detailed measurements remain available through Save baseline.");

        const int maxCharacters = 5000;
        string output = string.Join(Environment.NewLine, lines);
        return output.Length <= maxCharacters
            ? output
            : output[..(maxCharacters - (Environment.NewLine + "[Report shortened to fit copy limit.]").Length)] +
                Environment.NewLine + "[Report shortened to fit copy limit.]";
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string report = BuildCompactDiagnosticsReport();
            Clipboard.SetText(report);
            ShowStatus($"Compact report copied ({report.Length:N0} characters).");
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not copy diagnostics: {ex.Message}");
        }
    }

    private void ExportPerformanceBaseline_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            string path = Path.Combine(AppDataFolder, $"performance-baseline-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            string json = JsonSerializer.Serialize(CreatePerformanceReport(),
                new JsonSerializerOptions(JsonOptions) { WriteIndented = true });
            File.WriteAllText(path, json);
            ShowStatus($"Performance diagnostics exported: {path}");
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not export performance diagnostics: {ex.Message}");
        }
    }

}
