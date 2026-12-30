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
    // Called for every native render callback before the WPF dispatch coalescing guard.
    // Keep this method free of UI access; it runs on the native render thread.
    private void RecordFpsFrame()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previousFrame = Interlocked.Read(ref _lastNativeRenderTimestamp);
        bool resumedAfterIdle = previousFrame > 0 &&
            now - previousFrame > System.Diagnostics.Stopwatch.Frequency;
        Interlocked.Exchange(ref _lastNativeRenderTimestamp, now);
        if (_fpsWindowStartTimestamp == 0 || resumedAfterIdle)
        {
            _fpsWindowStartTimestamp = now;
            _fpsFrameCount = 0;
            Volatile.Write(ref _measuredFps, 0.0);
        }

        _fpsFrameCount++;
        double elapsed = (now - _fpsWindowStartTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (elapsed >= 0.5)
        {
            Volatile.Write(ref _measuredFps, _fpsFrameCount / Math.Max(0.001, elapsed));
            _fpsFrameCount = 0;
            _fpsWindowStartTimestamp = now;
        }
    }

    // WPF controls are refreshed on the dispatcher, never on the native render thread.
    private void UpdateDiagnosticsHudIfDue()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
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
        SystemResourceSnapshot? sample = _systemResourceMonitor?.Latest;
        UpdateDiagnosticsHud(sample);
        if (sample is null) return;

        if (_benchmarkRunning &&
            (_benchmarkResourceSamples.Count == 0 ||
             _benchmarkResourceSamples[^1].TimestampUtc != sample.TimestampUtc))
            _benchmarkResourceSamples.Add(sample);

        if (_benchmarkRunning && !string.IsNullOrWhiteSpace(sample.GpuCounterStatus) &&
            !sample.GpuCounterStatus.StartsWith("Windows GPU Engine", StringComparison.Ordinal))
            BenchmarkStatusText.ToolTip = sample.GpuCounterStatus;
    }

    private void UpdateDiagnosticsHud(SystemResourceSnapshot? sample)
    {
        RenderFrameMetrics render = _renderBackend.LastFrameMetrics;
        double frameMs = render.FrameCallbackIntervalMilliseconds;
        if (!double.IsFinite(frameMs) || frameMs > 1000.0) frameMs = 0;
        long lastFrame = Interlocked.Read(ref _lastNativeRenderTimestamp);
        double fps = lastFrame <= 0 ? 0 : FpsReading.Shown(Volatile.Read(ref _measuredFps),
            System.Diagnostics.Stopwatch.GetElapsedTime(lastFrame).TotalSeconds, frameMs);
        if (fps <= 0) frameMs = 0;
        string fpsText = fps <= 0 ? "FPS —" : $"FPS {fps:0}";
        _fpsText.Text = fps <= 0 ? "FPS 0" : $"FPS {fps:0}";
        string cpu = sample is null ? "CPU …" : $"CPU {sample.ProcessCpuPercentOfMachine:0}%";
        string gpu = sample is null ? "GPU …" : sample.ProcessGpuPeakEnginePercent > 0
            ? $"GPU {sample.ProcessGpuPeakEnginePercent:0}%" : "GPU N/A";
        string ram = sample is null ? "RAM …" : $"RAM {FormatResourceBytes(sample.ProcessWorkingSetBytes)}";
        string nextText = frameMs > 0
            ? $"{fpsText}  ·  {frameMs:0.0} ms  ·  {cpu}  ·  {gpu}  ·  {ram}"
            : $"{fpsText}  ·  {cpu}  ·  {gpu}  ·  {ram}";
        if (!string.Equals(DiagnosticsHudText.Text, nextText, StringComparison.Ordinal))
            DiagnosticsHudText.Text = nextText;
        string firstPersonText = BuildFirstPersonInputHudText();
        if (!string.Equals(_diagnosticsHudOverlay.FirstPersonInputText.Text, firstPersonText, StringComparison.Ordinal))
            _diagnosticsHudOverlay.FirstPersonInputText.Text = firstPersonText;
        UpdateDiagnosticsHudOverlayBounds();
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

    private string BuildFirstPersonInputHudText()
    {
        PointerButtonInputSource preferred = FirstPersonPointerInputRules.Resolve(
            _isInteractive, _interactiveMenuOpen, _rawMouseInput.IsRegistered, _renderHost.IsStarted);
        PointerLockFailure failure = _pointerLockController.LastFailure;
        long packetAge = _rawMouseInput.LastPacketAgeMilliseconds;
        string packetAgeText = packetAge < 0 ? "no packets" : $"{packetAge} ms";
        string lockState = _pointerLockController.IsLocked
            ? (_pointerLockController.IsClipApplied ? "locked/clip" : "locked/no-clip")
            : "unlocked";
        string failureText = failure.Operation == PointerLockFailureOperation.None
            ? "none" : $"{failure.Operation}:{failure.Win32ErrorCode}";
        return $"FP route {preferred} → last {_pointerButtonEventGate.LastAcceptedSource} · Raw {(_rawMouseInput.IsRegistered ? "ON" : "OFF")} {_rawMouseInput.PacketCount:N0} pkts ({packetAgeText}, err {_rawMouseInput.LastErrorCode})\n" +
               $"Lock {lockState} · clip error {failureText} · native capture {(_renderHost.IsNativePointerCaptured ? "YES" : "no")} " +
               $"({_renderHost.PointerCaptureEnabled}, buttons 0x{_renderHost.PointerButtonMask:X}) · held 0x{_pointerButtonEventGate.PressedMask:X}\n" +
               $"Transitions {_pointerButtonEventGate.AcceptedTransitions:N0} accepted / {_pointerButtonEventGate.DuplicateTransitions:N0} dup · mirrors " +
               $"{_pointerButtonEventGate.MatchedMirrors:N0}/{_pointerButtonEventGate.ExpiredMirrors:N0} match/expired · " +
               $"recovered {_pointerButtonEventGate.RecoveredReleases:N0} · pose/input/build " +
               $"{Interlocked.Read(ref _lastAppliedCameraPoseSequence)}/{Interlocked.Read(ref _lastAppliedInputSequence)}/{LastBuildActionCameraSequence}";
    }

    private object CreateFirstPersonInputReport()
    {
        PointerButtonInputSource preferred = FirstPersonPointerInputRules.Resolve(
            _isInteractive, _interactiveMenuOpen, _rawMouseInput.IsRegistered, _renderHost.IsStarted);
        PointerLockFailure failure = _pointerLockController.LastFailure;
        long recoveryTimestamp = Interlocked.Read(ref _lastPointerRecoveryTimestamp);
        long recoveryAgeMilliseconds = recoveryTimestamp <= 0 ? -1 :
            Math.Max(0, (long)((System.Diagnostics.Stopwatch.GetTimestamp() - recoveryTimestamp) *
                1000.0 / System.Diagnostics.Stopwatch.Frequency));

        return new
        {
            PreferredButtonSource = preferred.ToString(),
            LastAcceptedButtonSource = _pointerButtonEventGate.LastAcceptedSource.ToString(),
            LastAcceptedButton = _pointerButtonEventGate.LastAcceptedButton < 0
                ? "None" : ((PointerButtonKind)_pointerButtonEventGate.LastAcceptedButton).ToString(),
            LastAcceptedPressed = _pointerButtonEventGate.LastAcceptedPressed,
            LastAcceptedTimestampStopwatchTicks = _pointerButtonEventGate.LastAcceptedTimestamp,
            RawInput = new
            {
                InitializationAttempted = _rawMouseInput.InitializationAttempted,
                Registered = _rawMouseInput.IsRegistered,
                RegistrationWin32Error = _rawMouseInput.LastErrorCode,
                Packets = _rawMouseInput.PacketCount,
                MotionPackets = _rawMouseInput.MotionPacketCount,
                ButtonPackets = _rawMouseInput.ButtonPacketCount,
                LastPacketAgeMilliseconds = _rawMouseInput.LastPacketAgeMilliseconds,
                LastButtonPacketAgeMilliseconds = _rawMouseInput.LastButtonPacketAgeMilliseconds,
                LastDeviceHandle = $"0x{_rawMouseInput.LastPacketDevice:X}"
            },
            NativeRenderer = new
            {
                Started = _renderHost.IsStarted,
                PointerCaptureEnabled = _renderHost.PointerCaptureEnabled,
                ActualCaptureOwned = _renderHost.IsNativePointerCaptured,
                PointerButtonMask = _renderHost.PointerButtonMask
            },
            PointerLock = new
            {
                DesiredLocked = _pointerLockController.IsLocked,
                ClipApplied = _pointerLockController.IsClipApplied,
                LastFailureOperation = failure.Operation.ToString(),
                LastWin32ErrorCode = failure.Win32ErrorCode,
                FailureRevision = failure.Revision
            },
            Buttons = new
            {
                HeldMask = _pointerButtonEventGate.PressedMask,
                PhysicalPressedMask = Volatile.Read(ref _lastPhysicalPointerPressedMask),
                MissingReleaseMask = Volatile.Read(ref _lastMissingPointerReleaseMask),
                AcceptedTransitions = _pointerButtonEventGate.AcceptedTransitions,
                DuplicateTransitions = _pointerButtonEventGate.DuplicateTransitions,
                MirrorMatches = _pointerButtonEventGate.MatchedMirrors,
                ExpiredMirrors = _pointerButtonEventGate.ExpiredMirrors,
                PendingMirrors = _pointerButtonEventGate.PendingMirrors,
                RecoveredReleases = _pointerButtonEventGate.RecoveredReleases,
                LastRecoveryAgeMilliseconds = recoveryAgeMilliseconds
            },
            CameraSequence = new
            {
                LastAppliedPoseSequence = Interlocked.Read(ref _lastAppliedCameraPoseSequence),
                LastAppliedInputSequence = Interlocked.Read(ref _lastAppliedInputSequence),
                LastBuildActionPoseSequence = LastBuildActionCameraSequence
            },
            Notes = new[]
            {
                "Masks: left=1, right=2, middle=4.",
                "Raw Input packet counters count valid mouse packets handled by the active first-person window hook.",
                "ActualCaptureOwned is sampled on the WPF/native-window owner thread.",
                "A nonzero clip error is the last recorded Win32 failure; later successful retries do not erase its history."
            }
        };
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
            ReportSchema = "VoxelForge.PerformanceReport.v11",
            CapturedAtUtc = DateTime.UtcNow,
            ApplicationVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            FirstPersonInput = CreateFirstPersonInputReport(),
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
                ChunkSubmission = new
                {
                    CandidateChunks = _renderBackend.LastChunkCandidateCount,
                    ResidentMeshesFound = _renderBackend.LastChunkResidentTestCount,
                    DrawSubmissions = _renderBackend.LastChunkDrawSubmissionCount,
                    FarRegionsDrawn = _renderBackend.LastFarRegionDrawCount,
                    FrustumCulledChunks = _renderBackend.LastChunkFrustumCulledCount,
                    RenderDistanceCulledChunks = _renderBackend.LastChunkRenderDistanceCulledCount,
                    CaveCulledChunks = _renderBackend.LastChunkCaveCulledCount,
                    TemporaryFarFallbackChunks = _renderBackend.LastFarFallbackChunkCount,
                    TemporaryFarFallbackMissingChunks = _renderBackend.LastFarFallbackMissingChunkCount,
                    FarLod1Regions = _renderBackend.LastFarLod1RegionCount,
                    FarLod2Regions = _renderBackend.LastFarLod2RegionCount,
                    FarLod3Regions = _renderBackend.LastFarLod3RegionCount,
                    FarTransitionRegions = _renderBackend.LastFarTransitionRegionCount,
                    PendingFarRegionBuilds = _renderBackend.PendingFarRegionBuildCount,
                    PendingFarRegionUploads = _renderBackend.PendingFarRegionUploadCount,
                    AtlasUploadFailures = _renderBackend.AtlasUploadFailureCount,
                    GpuChunkUploadRefusals = _renderBackend.ChunkUploadRefusalCount,
                    GpuFarUploadRefusals = _renderBackend.FarUploadRefusalCount,
                    GpuEvictedChunks = _renderBackend.GpuEvictedChunkCount,
                    GpuEvictedRegions = _renderBackend.GpuEvictedRegionCount,
                    LastGpuShortage = _renderBackend.LastGpuShortage,
                    LastRejectedUploadBytes = _renderBackend.LastRejectedUploadBytes,
                    GpuBudgetBytes = MemoryBudget.GpuLimitBytes,
                    GpuTrackedBytes = MemoryBudget.GpuBytes,
                    GpuVertexUsedBytes = MemoryBudget.GpuVertexUsedBytes,
                    GpuVertexCapacityBytes = MemoryBudget.GpuVertexCapacityBytes,
                    GpuRefusalEvents = MemoryBudget.GpuRefusalEvents,
                    GpuRefusedBytes = MemoryBudget.GpuRefusedBytes
                },
                RayChunkRendering = new
                {
                    GpuResidentChunks = _renderBackend.RayVoxelGpuChunkCount,
                    GpuUniqueShapes = _renderBackend.RayVoxelGpuShapeCount,
                    GpuTextureBytes = _renderBackend.RayVoxelGpuTextureBytes,
                    ChunksSubmitted = _renderBackend.LastRayVoxelInstanceCount,
                    Draws = _renderBackend.LastRayVoxelBatchCount,
                    ProxyVerticesSubmitted = _renderBackend.LastRayVoxelProxyVertexCount,
                    Notes = "Complex custom shapes and microvoxels, ray traced per chunk with instanced boxes, in the last completed render callback."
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
                FrameRateLimit = _maxFrameRate,
                RequestedRenderDistance = _renderDistanceBlocks,
                RenderDistance = EffectiveRenderDistanceBlocks,
                RenderResolutionScale = _renderResolutionScale,
                RenderTests = new { _renderSkyEnabled, _renderVoidEnabled, _renderFloorEnabled, _renderGridEnabled, _renderChunksEnabled,
                    _gridRegionCacheEnabled, _greedyMeshingEnabled,
                    _blockFaceCullingEnabled, _blockAmbientOcclusionEnabled, _blockSunlightShadingEnabled, _blockAtmosphericFadeEnabled,
                    _pixelCrispUpscalingEnabled, _nearestBlockTexturesEnabled, _renderParticlesEnabled, _renderEditorOverlaysEnabled, _adaptiveMeshWorkersEnabled,
                    _emergencyFallbackEnabled },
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
            FeatureIssues = FeatureIssueTracker.GetRecent(50),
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
            $"Viewport: {OpenGlViewport.ActualWidth:0} x {OpenGlViewport.ActualHeight:0} | native rolling FPS {Volatile.Read(ref _measuredFps):0} | last frame interval {frame.FrameCallbackIntervalMilliseconds:0.00} ms | render CPU {frame.CpuMilliseconds:0.00} ms",
            $"Settings: FPS cap={(_maxFrameRate <= 0 ? "Uncapped" : _maxFrameRate.ToString())} | scale={_renderResolutionScale:0.00} | greedy={_greedyMeshingEnabled} | face-cull={_blockFaceCullingEnabled} | AO={_blockAmbientOcclusionEnabled} | sunlight={_blockSunlightShadingEnabled}",
            $"Chunk meshes: {_renderBackend.ResidentChunkMeshCount:N0} | packed vertices {PackedVoxelVertexBuilder.Stride} B (44 B float) | candidates {_renderBackend.LastChunkCandidateCount:N0} | resident tests {_renderBackend.LastChunkResidentTestCount:N0} | draw submissions {_renderBackend.LastChunkDrawSubmissionCount:N0} | frustum/cave culled {_renderBackend.LastChunkFrustumCulledCount:N0}/{_renderBackend.LastChunkCaveCulledCount:N0}",
            $"Far LOD: drawn {_renderBackend.LastFarRegionDrawCount:N0} | levels 1/2/3 {_renderBackend.LastFarLod1RegionCount:N0}/{_renderBackend.LastFarLod2RegionCount:N0}/{_renderBackend.LastFarLod3RegionCount:N0} | transitions {_renderBackend.LastFarTransitionRegionCount:N0} | fallback chunks {_renderBackend.LastFarFallbackChunkCount:N0} | missing fallback {_renderBackend.LastFarFallbackMissingChunkCount:N0} | builds/uploads {_renderBackend.PendingFarRegionBuildCount:N0}/{_renderBackend.PendingFarRegionUploadCount:N0} | atlas failures {_renderBackend.AtlasUploadFailureCount:N0}",
            ChunkLifecycleRecorder.BuildReport(),
            $"Chunk loading: mesh build last/peak {Volatile.Read(ref _lastMeshBuildMs):0}/{Volatile.Read(ref _peakMeshBuildMs):0} ms | building {_chunkBuildCancellations.Count:N0} | upload queue {_renderBackend.PendingChunkUploadCount:N0} | dropped {_chunkMeshesRefused.Count:N0} | view cap {(GpuViewCap.Radius == int.MaxValue ? "none" : GpuViewCap.Radius.ToString())} | last shortage {GpuViewCap.Shortage} | ray GPU chunks/shapes {_renderBackend.RayVoxelGpuChunkCount:N0}/{_renderBackend.RayVoxelGpuShapeCount:N0} | instances {_renderBackend.LastRayVoxelInstanceCount:N0}/{_renderBackend.LastRayVoxelBatchCount:N0} | 3D triangle backups {RayFallback.Requests:N0} (driver errors {RayFallback.DriverErrors:N0})",
            $"Lighting work per chunk last/peak: skylight flood {Volatile.Read(ref _lastSkylightMapMs):0.00}/{Volatile.Read(ref _peakSkylightMapMs):0.00} ms | light texture {Volatile.Read(ref _lastLightVolumeMs):0.00}/{Volatile.Read(ref _peakLightVolumeMs):0.00} ms | total light preparation {Volatile.Read(ref _lastLightingPrepMs):0.00}/{Volatile.Read(ref _peakLightingPrepMs):0.00} ms",
            $"GPU allocations: budget {FormatResourceBytes(MemoryBudget.GpuLimitBytes)} | tracked {FormatResourceBytes(MemoryBudget.GpuBytes)} | vertices {FormatResourceBytes(MemoryBudget.GpuVertexUsedBytes)}/{FormatResourceBytes(MemoryBudget.GpuVertexCapacityBytes)} | refused chunk/far {_renderBackend.ChunkUploadRefusalCount:N0}/{_renderBackend.FarUploadRefusalCount:N0} | evicted chunks/regions {_renderBackend.GpuEvictedChunkCount:N0}/{_renderBackend.GpuEvictedRegionCount:N0} | last {_renderBackend.LastGpuShortage} {FormatResourceBytes(_renderBackend.LastRejectedUploadBytes)} | driver refusals {MemoryBudget.GpuRefusalEvents:N0} ({FormatResourceBytes(MemoryBudget.GpuRefusedBytes)})",
            $"First-person route: preferred {FirstPersonPointerInputRules.Resolve(_isInteractive, _interactiveMenuOpen, _rawMouseInput.IsRegistered, _renderHost.IsStarted)} | last accepted {_pointerButtonEventGate.LastAcceptedSource} {_pointerButtonEventGate.LastAcceptedButton} {(_pointerButtonEventGate.LastAcceptedPressed ? "down" : "up")}",
            $"Raw Input: registered {_rawMouseInput.IsRegistered} (attempted {_rawMouseInput.InitializationAttempted}), Win32 error {_rawMouseInput.LastErrorCode} | packets {_rawMouseInput.PacketCount:N0}, motion {_rawMouseInput.MotionPacketCount:N0}, buttons {_rawMouseInput.ButtonPacketCount:N0}, last packet age {_rawMouseInput.LastPacketAgeMilliseconds} ms, last button age {_rawMouseInput.LastButtonPacketAgeMilliseconds} ms",
            $"Pointer lock: desired {_pointerLockController.IsLocked}, clip applied {_pointerLockController.IsClipApplied}, last failure {_pointerLockController.LastFailure.Operation} Win32 {_pointerLockController.LastWin32ErrorCode} | native started {_renderHost.IsStarted}, capture enabled {_renderHost.PointerCaptureEnabled}, HWND owns capture {_renderHost.IsNativePointerCaptured}, native mask 0x{_renderHost.PointerButtonMask:X}",
            $"Buttons: logical 0x{_pointerButtonEventGate.PressedMask:X}, physical 0x{Volatile.Read(ref _lastPhysicalPointerPressedMask):X}, missing 0x{Volatile.Read(ref _lastMissingPointerReleaseMask):X} | accepted {_pointerButtonEventGate.AcceptedTransitions:N0}, duplicate {_pointerButtonEventGate.DuplicateTransitions:N0}, mirror match/expired/pending {_pointerButtonEventGate.MatchedMirrors:N0}/{_pointerButtonEventGate.ExpiredMirrors:N0}/{_pointerButtonEventGate.PendingMirrors:N0}, recovered {_pointerButtonEventGate.RecoveredReleases:N0}",
            $"Camera sequences: applied pose {Interlocked.Read(ref _lastAppliedCameraPoseSequence)}, applied input {Interlocked.Read(ref _lastAppliedInputSequence)}, last build action {LastBuildActionCameraSequence}",
            $"Memory: working set {FormatResourceBytes(process.WorkingSet64)} | private {FormatResourceBytes(process.PrivateMemorySize64)} | managed {FormatResourceBytes(GC.GetTotalMemory(false))} | threads {process.Threads.Count}"
        };

        if (sample is { } resources)
        {
            string gpu = resources.ProcessGpuPeakEnginePercent > 0
                ? $"{resources.ProcessGpuPeakEnginePercent:0.0}%"
                : "N/A";
            lines.Add($"Usage: app CPU {resources.ProcessCpuPercentOfMachine:0.0}% | system CPU {resources.SystemCpuPercent:0.0}% | app GPU {gpu} | dedicated GPU memory {FormatResourceBytes(resources.ProcessDedicatedGpuBytes)} | shared GPU memory {FormatResourceBytes(resources.ProcessSharedGpuBytes)}");
        }
        else
            lines.Add("Usage: live CPU/GPU sample unavailable; run the benchmark to collect resource data.");

        FeatureIssue[] recentIssues = FeatureIssueTracker.GetRecent(12);
        if (recentIssues.Length == 0)
            lines.Add("Recent feature issues: none recorded.");
        else
        {
            lines.Add("Recent feature issues (oldest to newest):");
            foreach (FeatureIssue issue in recentIssues)
            {
                string related = string.IsNullOrWhiteSpace(issue.RelatedFeature) ? "" : $" -> {issue.RelatedFeature}";
                string detail = string.IsNullOrWhiteSpace(issue.Detail) ? "" : $" ({issue.Detail})";
                lines.Add($"{issue.TimestampUtc:HH:mm:ss} {issue.Feature}{related} / {issue.Operation}: {issue.Message}{detail}");
            }
        }

        if (_lastBenchmarkReport is { } report)
        {
            lines.Add("");
            lines.Add(BuildBenchmarkSummary(report));
        }
        else
            lines.Add("Benchmark: not run yet. Click Run tests to collect performance results.");

        lines.Add("");
        lines.Add("Use Copy diagnostics to share this compact report.");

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
            ShowStatus("Report copied");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Diagnostics copy failed: {ex}");
            ShowStatus("Copy failed");
        }
    }


}
