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
    private void PublishRenderSnapshot(TimeSpan delta)
    {
        bool diagnosticsActive = _benchmarkRunning && _benchmarkCollectRenderSamples;
        bool schedulerSamplingActive = !diagnosticsActive && _workerSchedulerWindowTimer.IsEnabled;
        bool collectPhaseMetrics = diagnosticsActive || schedulerSamplingActive;
        long callbackStart = collectPhaseMetrics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try
        {
            if (!_openGlAvailable) return;

            ApplyLatestPlayerMotionSnapshot();
            if (_isInteractive && !_interactiveMenuOpen && !_rightDragging && !_leftDragging)
                UpdatePreview(RendererViewportCenter, minimumIntervalMilliseconds: 80);
            if (!Demo7EngineMode.Active && _glUploadedAtlasRevision != _glAtlasRevision) UploadOpenGlTextureAtlas();
            if (CurrentCamera is null) return;
            long snapshotPreparationStart = collectPhaseMetrics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            RenderCameraState camera;
            if (CurrentCamera is PerspectiveCamera perspective)
            {
                var look = perspective.LookDirection;
                if (look.LengthSquared < 1e-10) return;
                look.Normalize();
                var up = perspective.UpDirection;
                up.Normalize();
                camera = new RenderCameraState(
                    new OpenTK.Mathematics.Vector3((float)perspective.Position.X, (float)perspective.Position.Y, (float)perspective.Position.Z),
                    new OpenTK.Mathematics.Vector3((float)look.X, (float)look.Y, (float)look.Z),
                    new OpenTK.Mathematics.Vector3((float)up.X, (float)up.Y, (float)up.Z),
                    false, (float)(perspective.FieldOfView * Math.PI / 180.0), 0, // WPF stores horizontal FOV; GL converts it to vertical.
                    (float)perspective.NearPlaneDistance, (float)perspective.FarPlaneDistance);
            }
            else if (CurrentCamera is OrthographicCamera orthographic)
            {
                var look = orthographic.LookDirection;
                if (look.LengthSquared < 1e-10) return;
                look.Normalize();
                var up = orthographic.UpDirection;
                up.Normalize();
                camera = new RenderCameraState(
                    new OpenTK.Mathematics.Vector3((float)orthographic.Position.X, (float)orthographic.Position.Y, (float)orthographic.Position.Z),
                    new OpenTK.Mathematics.Vector3((float)look.X, (float)look.Y, (float)look.Z),
                    new OpenTK.Mathematics.Vector3((float)up.X, (float)up.Y, (float)up.Z),
                    true, 0, (float)orthographic.Width,
                    (float)orthographic.NearPlaneDistance, (float)orthographic.FarPlaneDistance);
            }
            else return;

            int pixelWidth = Math.Max(1, Volatile.Read(ref _rendererPixelWidth));
            int pixelHeight = Math.Max(1, Volatile.Read(ref _rendererPixelHeight));
            bool fallbackActive = !_benchmarkRunning && _emergencyFallbackEnabled && _emergencyQualityFallbackActive;
            double effectiveRenderDistance = EffectiveRenderDistanceBlocks;
            double effectiveVerticalRenderDistance = VerticalRenderDistanceChunks * (double)RenderChunkSize;
            double renderDistance = fallbackActive
                ? Math.Min(effectiveRenderDistance, 96.0)
                : effectiveRenderDistance;
            double verticalRenderDistance = fallbackActive
                ? Math.Min(effectiveVerticalRenderDistance, 96.0)
                : effectiveVerticalRenderDistance;
            long lastOrbitInput = Volatile.Read(ref _lastOrbitCameraInputTimestamp);
            bool orbitCameraInMotion = lastOrbitInput != 0 &&
                System.Diagnostics.Stopwatch.GetTimestamp() - lastOrbitInput <=
                System.Diagnostics.Stopwatch.Frequency * 0.18;
            // Custom 3D blocks add substantial fragment work when many shapes fill
            // the viewport. Render camera motion at 75% resolution (56% of pixels),
            // then restore the configured scale 180 ms after the last orbit input.
            // This is temporary and does not change saved render-quality settings.
            float configuredRenderScale = (float)_renderResolutionScale;
            float renderScale = fallbackActive
                ? Math.Min(configuredRenderScale, 0.5f)
                : orbitCameraInMotion ? Math.Min(configuredRenderScale, 0.75f) : configuredRenderScale;
            bool customBlockBuildMode = _isBuildingCustomBlock;
            RenderQualitySettings renderQuality = new(
                !customBlockBuildMode && _showEditorGrid && _renderGridEnabled && !fallbackActive,
                customBlockBuildMode || fallbackActive ? 0 : _gridDetail,
                _renderVoidEnabled,
                !customBlockBuildMode && _renderFloorEnabled,
                !customBlockBuildMode && _renderGridEnabled && !fallbackActive,
                _renderChunksEnabled,
                _renderSkyEnabled,
                _renderParticlesEnabled,
                _renderEditorOverlaysEnabled);
            RenderOptimizationSettings renderOptimizations = new(
                _gridRegionCacheEnabled,
                _pixelCrispUpscalingEnabled,
                _blockAmbientOcclusionEnabled,
                _blockSunlightShadingEnabled,
                _blockAtmosphericFadeEnabled,
                _nearestBlockTexturesEnabled,
                _microvoxelLodEnabled);
            // Grid/floor are centered on the active world focus, not the orbit camera eye.
            // Orbiting and looking around therefore do not regenerate the ground patch.
            Point3D gridCenter = _isInteractive ? _cameraEye : _focus;
            OpenTK.Mathematics.Vector2 gridAnchor = new((float)gridCenter.X, (float)gridCenter.Z);
            bool collectGpuDiagnostics = diagnosticsActive;
            if (!collectGpuDiagnostics && _renderBackend.HasPendingUploads)
            {
                // Sample sparsely under upload pressure; OpenGL timer queries are nonblocking.
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long sampleInterval = System.Diagnostics.Stopwatch.Frequency / 8;
                if (_lastUploadGpuTimingSampleTimestamp == 0 ||
                    now - _lastUploadGpuTimingSampleTimestamp >= sampleInterval)
                {
                    _lastUploadGpuTimingSampleTimestamp = now;
                    collectGpuDiagnostics = true;
                }
            }
            if (_benchmarkRunning && _benchmarkCollectRenderSamples)
                renderQuality = ApplyBenchmarkRenderQuality(renderQuality);
            var frameSnapshot = new RenderFrameSnapshot(
                delta, camera, gridAnchor, pixelWidth, pixelHeight, renderDistance,
                verticalRenderDistance, renderScale, renderQuality, renderOptimizations,
                diagnosticsActive, collectGpuDiagnostics,
                _isInteractive && !_interactiveMenuOpen && IsActive);
            if (collectPhaseMetrics)
            {
                double snapshotPreparationMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - snapshotPreparationStart) *
                    1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _performancePhases.RecordRenderSnapshotPreparation(snapshotPreparationMilliseconds);
            }
            _renderCoordinator.Publish(in frameSnapshot);
            _renderHost.RequestRender();
        }
        catch (Exception ex)
        {
            // Keep the editor alive if a driver or shader fails; surface the issue in the status area.
            if (StatusToastText is not null) StatusToastText.Text = $"Graphics renderer: {ex.Message}";
            if (StatusToast is not null) StatusToast.Visibility = Visibility.Visible;
        }
        finally
        {
            if (collectPhaseMetrics)
            {
                double callbackMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - callbackStart) *
                    1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _performancePhases.RecordWpfCallback(callbackMilliseconds);
            }
        }
    }

    private bool HasPendingChunkWork() =>
        Volatile.Read(ref _activeChunkBuildJobs) > 0 ||
        _chunkBuildCancellations.Count > 0 ||
        _urgentChunkBuilds.Count > 0 ||
        (_chunkBuildQueueDirty && (_chunkStreamingTimer.IsEnabled || _chunkBuildDebounceTimer.IsEnabled));

    private void EnsureWorkerSchedulerSampling()
    {
        if (_benchmarkRunning || _renderShutdown.IsCancellationRequested) return;
        _performancePhases.SetEnabled(true);
        if (!_workerSchedulerWindowTimer.IsEnabled)
            _workerSchedulerWindowTimer.Start();
        StartDispatcherLatencyProbe();
    }

    private void WorkerSchedulerWindowTimer_Tick(object? sender, EventArgs e)
    {
        if (_benchmarkRunning)
        {
            _workerSchedulerWindowTimer.Stop();
            return;
        }
        if (!HasPendingChunkWork())
        {
            _workerSchedulerWindowTimer.Stop();
            StopDispatcherLatencyProbe();
            _performancePhases.SetEnabled(false);
            return;
        }

        PerformancePhaseSnapshot phaseWindow = _performancePhases.TakeWindowSnapshot();
        OnPerformancePhaseWindowCompleted(phaseWindow);
    }

    private void StartDispatcherLatencyProbe()
    {
        if (Interlocked.Exchange(ref _dispatcherLatencyProbeRunning, 1) != 0) return;
        try
        {
            _dispatcherLatencyProbe.Change(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
        }
        catch (ObjectDisposedException)
        {
            Interlocked.Exchange(ref _dispatcherLatencyProbeRunning, 0);
        }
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
            _renderShutdown.IsCancellationRequested || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (Volatile.Read(ref _dispatcherLatencyProbeRunning) == 0) return;

        // Each priority owns its own in-flight slot. A starved Background/ContextIdle
        // callback must never suppress the next Input/Render/Normal measurement.
        _dispatcherPrioritySampler.Sample(
            Dispatcher,
            () => Volatile.Read(ref _dispatcherLatencyProbeRunning) != 0 &&
                  IsActive && WindowState != System.Windows.WindowState.Minimized,
            (priority, milliseconds) =>
            {
                if (priority == DispatcherPriority.Input)
                    _performancePhases.RecordDispatcherLateness(milliseconds);
                else if (priority == DispatcherPriority.Background)
                    _performancePhases.RecordDispatcherBackgroundLateness(milliseconds);
            });
    }

    private void RenderBackend_RenderWorkReady() => RequestViewportRender();

    private void FramePacingRetryTimer_Tick(object? sender, EventArgs e)
    {
        _framePacingRetryTimer.Stop();
        RequestViewportRender();
    }

    // Worker changes are coalesced into the latest immutable native-render snapshot.

}
