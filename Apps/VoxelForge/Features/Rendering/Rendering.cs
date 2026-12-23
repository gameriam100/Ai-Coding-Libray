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
            if (_glUploadedAtlasRevision != _glAtlasRevision) UploadOpenGlTextureAtlas();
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
    private void RequestViewportRender()
    {
        if (!_openGlAvailable || _renderShutdown.IsCancellationRequested ||
            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (Interlocked.Exchange(ref _viewportInvalidationPending, 1) != 0)
            return;

        try
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                Interlocked.Exchange(ref _viewportInvalidationPending, 0);
                if (!_openGlAvailable || _renderShutdown.IsCancellationRequested ||
                    !IsVisible || WindowState == System.Windows.WindowState.Minimized)
                    return;
                PublishRenderSnapshot(TimeSpan.Zero);
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _viewportInvalidationPending, 0);
        }
    }


    private void RenderHost_ContextReady()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            _openGlAvailable = true;
            _diagnosticsHudOverlay.Attach(_renderHost.NativeHandle);
            UpdateNativeRendererBounds();
            if (_editorStateInitialized) UpdateChunkVisibility(true);
            RequestViewportRender();
        }));
    }

    private void RenderHost_FramebufferResized(int width, int height)
    {
        Interlocked.Exchange(ref _rendererPixelWidth, Math.Max(1, width));
        Interlocked.Exchange(ref _rendererPixelHeight, Math.Max(1, height));
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(RequestViewportRender));
    }

    private bool TryGetViewportPointFromScreen(double screenX, double screenY, out Point viewportPoint)
    {
        try
        {
            viewportPoint = OpenGlViewport.PointFromScreen(new Point(screenX, screenY));
            return true;
        }
        catch (InvalidOperationException)
        {
            viewportPoint = default;
            return false;
        }
    }

    private Point ToRendererViewportPoint(Point viewportPoint) =>
        new(viewportPoint.X - _rendererViewportLeftDip, viewportPoint.Y);

    private Point RendererViewportCenter =>
        new(RendererViewportWidthDip * 0.5, RendererViewportHeightDip * 0.5);

    private double RendererViewportWidthDip => Math.Max(1, _rendererViewportWidthDip);
    private double RendererViewportHeightDip => Math.Max(1, _rendererViewportHeightDip);

    private Point GetCurrentRendererPointerPosition()
    {
        if (_renderHost.TryGetPointerPosition(out double screenX, out double screenY) &&
            TryGetViewportPointFromScreen(screenX, screenY, out Point viewportPoint))
            return ToRendererViewportPoint(viewportPoint);
        return RendererViewportCenter;
    }

    private void RenderHost_PointerButtonChanged(
        RenderPointerButton button, bool pressed, double screenX, double screenY)
    {
        if (_isInteractive && !_interactiveMenuOpen && _rawMouseInput.IsRegistered) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_renderShutdown.IsCancellationRequested) return;

                bool firstPersonGameplay = _isInteractive && !_interactiveMenuOpen;
                Point point;
                if (firstPersonGameplay)
                {
                    point = new Point(_rendererViewportLeftDip + RendererViewportCenter.X, RendererViewportCenter.Y);
                }
                else if (TryGetViewportPointFromScreen(screenX, screenY, out Point screenPoint))
                {
                    point = screenPoint;
                }
                else if (!pressed)
                {
                    point = new Point(_rendererViewportLeftDip + _lastPreviewPoint.X, _lastPreviewPoint.Y);
                }
                else
                {
                    return;
                }

                MouseButton mapped = button switch
                {
                    RenderPointerButton.Left => MouseButton.Left,
                    RenderPointerButton.Right => MouseButton.Right,
                    _ => MouseButton.Middle
                };
                if (pressed)
                    WorldView_MouseDownCore(mapped, point, nativeInput: true);
                else
                    WorldView_MouseUpCore(mapped, point, nativeInput: true);
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void RenderHost_PointerMoved(
        double screenX, double screenY, bool leftPressed, bool rightPressed, bool middlePressed)
    {
        Volatile.Write(ref _nativePointerScreenX, screenX);
        Volatile.Write(ref _nativePointerScreenY, screenY);
        int buttons = (leftPressed ? 1 : 0) | (rightPressed ? 2 : 0) | (middlePressed ? 4 : 0);
        Interlocked.Exchange(ref _nativePointerButtons, buttons);
        if (Interlocked.Exchange(ref _nativePointerMovePending, 1) != 0) return;

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                Interlocked.Exchange(ref _nativePointerMovePending, 0);
                if (_renderShutdown.IsCancellationRequested) return;
                bool firstPersonRawInput = _isInteractive && !_interactiveMenuOpen && _rawMouseInput.IsRegistered;
                Point point;
                if (firstPersonRawInput)
                {
                    point = new Point(_rendererViewportLeftDip + RendererViewportCenter.X, RendererViewportCenter.Y);
                }
                else
                {
                    double x = Volatile.Read(ref _nativePointerScreenX);
                    double y = Volatile.Read(ref _nativePointerScreenY);
                    if (!TryGetViewportPointFromScreen(x, y, out point)) return;
                }
                int state = Volatile.Read(ref _nativePointerButtons);
                WorldView_MouseMoveCore(point,
                    (state & 1) != 0, (state & 2) != 0, (state & 4) != 0,
                    nativeInput: true);
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _nativePointerMovePending, 0);
        }
    }

    private void RenderHost_PointerWheel(double delta)
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input,
                new Action(() => WorldView_MouseWheelCore(delta)));
        }
        catch (InvalidOperationException) { }
    }

    private void RenderHost_FrameRendered(RenderFrameMetrics metrics)
    {
        if (Interlocked.Exchange(ref _renderMetricsDispatchPending, 1) != 0) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref _renderMetricsDispatchPending, 0);
                if (_renderShutdown.IsCancellationRequested || Dispatcher.HasShutdownStarted) return;
                Interlocked.Exchange(ref _lastRenderTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
                RecordFpsFrame();
                if (!_softwareGpuWarningShown && _renderBackend.IsSoftwareRenderer)
                {
                    _softwareGpuWarningShown = true;
                    ShowStatus("Software OpenGL renderer detected · select a high-performance GPU for VoxelForge in Windows Graphics Settings");
                }
                if (!_benchmarkRunning)
                    ApplyEmergencyQualityFallbackIfNeeded(metrics);
                if (_benchmarkRunning && _benchmarkCollectRenderSamples)
                {
                    RecordRenderDiagnostics();
                    RecordBenchmarkFrame(metrics);
                }
                else if (_workerSchedulerWindowTimer.IsEnabled)
                {
                    _performancePhases.RecordRenderFrame(
                        metrics.FrameCallbackIntervalMilliseconds, metrics.CpuMilliseconds);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _renderMetricsDispatchPending, 0);
        }
    }

    private void RenderHost_Failed(Exception exception)
    {
        try
        {
            string logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoxelForge");
            Directory.CreateDirectory(logDirectory);
            File.AppendAllText(Path.Combine(logDirectory, "renderer-error.log"),
                $"[{DateTimeOffset.Now:O}]{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                _openGlAvailable = false;
                if (DiagnosticsHudText is not null)
                {
                    DiagnosticsHudText.Text = $"RENDER ERROR · {exception.GetType().Name}: {exception.Message}";
                    DiagnosticsHudBorder.Visibility = Visibility.Visible;
                }
                ShowStatus($"OpenGL renderer startup failed: {exception.Message}");
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void RenderHost_Closed()
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (Volatile.Read(ref _graphicsShutdownState) == 1 &&
                    _renderCoordinator.GraphicsResourcesReleased)
                {
                    Interlocked.Exchange(ref _graphicsShutdownState, 2);
                    if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished) Close();
                }
                else if (_openGlAvailable && !_renderShutdown.IsCancellationRequested)
                {
                    _openGlAvailable = false;
                    ShowStatus("The native render window closed.");
                }
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void UpdateDiagnosticsHudOverlayBounds()
    {
        if (_diagnosticsHudOverlay is null ||
            !_renderHost.TryGetClientScreenBounds(out int left, out int top, out int right, out int bottom))
            return;
        _diagnosticsHudOverlay.UpdateBounds(Math.Max(1, right - left), Math.Max(1, bottom - top));
    }

    private void UpdateNativeRendererBounds()
    {
        if (!IsLoaded || OpenGlViewport is null || GuiPanel is null) return;
        try
        {
            const double viewportInsetDip = 8;
            double leftDip = viewportInsetDip;
            double rightDip = Math.Max(leftDip + 1, OpenGlViewport.ActualWidth - viewportInsetDip);
            double heightDip = Math.Max(1, OpenGlViewport.ActualHeight);
            _rendererViewportLeftDip = leftDip;
            _rendererViewportWidthDip = Math.Max(1, rightDip - leftDip);
            _rendererViewportHeightDip = heightDip;
            Point topLeft = OpenGlViewport.PointToScreen(new Point(leftDip, 0));
            Point bottomRight = OpenGlViewport.PointToScreen(new Point(rightDip, heightDip));
            int left = (int)Math.Round(topLeft.X);
            int top = (int)Math.Round(topLeft.Y);
            int width = Math.Max(1, (int)Math.Round(bottomRight.X - topLeft.X));
            int height = Math.Max(1, (int)Math.Round(bottomRight.Y - topLeft.Y));
            int clipLeftPixels = 0;
            if (GuiPanel.Visibility == Visibility.Visible && GuiPanel.ActualWidth > 0)
            {
                double panelEdgeDip = GuiPanel.Margin.Left + GuiPanel.ActualWidth + 18;
                Point panelEdge = OpenGlViewport.PointToScreen(new Point(panelEdgeDip, 0));
                clipLeftPixels = Math.Clamp((int)Math.Round(panelEdge.X - topLeft.X), 0, width - 1);
            }
            if (width - clipLeftPixels < 160 || height < 120)
            {
                _renderHost.SetVisible(false);
                return;
            }

            _renderHost.SetBounds(left, top, width, height);
            _renderHost.SetClipLeft(clipLeftPixels);
            _renderHost.SetVisible(WindowState != System.Windows.WindowState.Minimized && IsVisible);
            UpdateDiagnosticsHudOverlayBounds();
        }
        catch (InvalidOperationException) { }
    }

    private void UpdateNativeRendererVisibility()
    {
        _renderHost.SetVisible(IsVisible && WindowState != System.Windows.WindowState.Minimized);
        if (WindowState != System.Windows.WindowState.Minimized)
            UpdateNativeRendererBounds();
    }

    private void ResetEmergencyQuality_Click(object sender, RoutedEventArgs e)
    {
        _emergencyPerformanceGuard.Reset();
        _emergencyQualityFallbackActive = false;
        ShowStatus(_emergencyFallbackEnabled ? "Visual quality restored · fallback armed" : "Visual quality restored");
        RequestViewportRender();
    }

    private bool IsViewportUnderActiveLoad()
    {
        return IsActive && WindowState != System.Windows.WindowState.Minimized && OpenGlViewport is { IsVisible: true } &&
            (_movementTimerRunning || _editTimer.IsEnabled || _particleTimer.IsEnabled ||
             Volatile.Read(ref _activeChunkBuildJobs) > 0);
    }

    private void ApplyEmergencyQualityFallbackIfNeeded(in RenderFrameMetrics metrics)
    {
        if (!_emergencyFallbackEnabled || _emergencyQualityFallbackActive) return;
        if (!_emergencyPerformanceGuard.Observe(metrics, IsViewportUnderActiveLoad())) return;

        _emergencyQualityFallbackActive = true;
        ShowStatus($"Emergency visual quality enabled · {_emergencyPerformanceGuard.ActivationReason}");
        RequestViewportRender();
    }

    private void UploadOpenGlTextureAtlas()
    {
        _particleTextureColorCache.Clear();
        var layers = new List<byte[]>(_blocks.Count * 3);
        foreach (var block in _blocks)
        {
            layers.Add(BitmapToBgra16(block.TopTexture ?? block.Texture));
            layers.Add(BitmapToBgra16(block.BottomTexture ?? block.Texture));
            layers.Add(BitmapToBgra16(block.SideTexture ?? block.Texture));
        }
        _renderBackend.SetTextureAtlas(layers);
        _glUploadedAtlasRevision = _glAtlasRevision;
    }

    private static byte[] BitmapToBgra16(BitmapSource? source)
    {
        if (source is null)
        {
            var fallback = new byte[16 * 16 * 4];
            for (int i = 0; i < 256; i++)
            {
                int p = i * 4;
                fallback[p] = fallback[p + 1] = fallback[p + 2] = fallback[p + 3] = 255;
            }
            return fallback;
        }
        BitmapSource converted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        if (converted.PixelWidth != 16 || converted.PixelHeight != 16)
            throw new InvalidDataException(
                $"Block textures must be exactly 16x16 pixels; received {converted.PixelWidth}x{converted.PixelHeight}.");

        const int stride = 16 * 4;
        byte[] sourcePixels = new byte[stride * 16];
        converted.CopyPixels(sourcePixels, stride, 0);
        var output = new byte[stride * 16];
        // OpenGL's texture origin is bottom-left; flip rows only. Never resize,
        // interpolate, crop, or otherwise alter the source texels.
        for (int y = 0; y < 16; y++)
            System.Buffer.BlockCopy(sourcePixels, y * stride, output, (15 - y) * stride, stride);
        return output;
    }

    private static Color ParseHexColor(string hex)
    {
        string value = hex.TrimStart('#');
        if (value.Length != 6) throw new FormatException($"Invalid RGB color: {hex}");
        return Color.FromRgb(Convert.ToByte(value.Substring(0, 2), 16),
            Convert.ToByte(value.Substring(2, 2), 16), Convert.ToByte(value.Substring(4, 2), 16));
    }

    // This reproduces the original VoxelForge 16x16 pixel texture generator. The
    // seed and pixel recipes intentionally match the original visual reference so native
    // blocks keep the same stone, dirt, sand, cobble, wool and concrete patterns.
    private static BitmapSource MakeTexture(string type, string baseHex)
    {
        const int size = 16;
        var pixels = new Color[size, size];
        Color Read(string hex) => ParseHexColor(hex);
        byte Clamp(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
        Color Rgb(double r, double g, double b) => Color.FromRgb(Clamp(r), Clamp(g), Clamp(b));
        Color baseColor = Read(baseHex);

        int seed = 1337;
        string seedText = $"{type}:{baseHex}";
        unchecked
        {
            foreach (char ch in seedText) seed = seed * 31 + ch;
        }
        long randomSeed = Math.Abs((long)seed) % 2147483646L;
        if (randomSeed == 0) randomSeed = 1;
        double Rand()
        {
            randomSeed = (randomSeed * 16807L) % 2147483647L;
            return (randomSeed - 1) / 2147483646.0;
        }
        void Pixel(int x, int y, Color color, int width = 1, int height = 1)
        {
            for (int py = Math.Max(0, y); py < Math.Min(size, y + height); py++)
                for (int px = Math.Max(0, x); px < Math.Min(size, x + width); px++)
                    pixels[px, py] = color;
        }
        void Fill(Color color)
        {
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++) pixels[x, y] = color;
        }
        void PaintPixelTexture(string c0, string c1, string c2, double darkChance = 0.16, double lightChance = 0.14)
        {
            Color p0 = Read(c0), p1 = Read(c1), p2 = Read(c2);
            // Keep the full 16x16 texel grid available to the artwork. Painting
            // 2x2 cells made these materials read like an 8x8 texture when viewed close-up.
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    double n = Rand();
                    Pixel(x, y, n < darkChance ? p2 : n > 1 - lightChance ? p1 : p0);
                }
        }

        switch (type)
        {
            case "wool":
                for (int y = 0; y < 16; y++)
                    for (int x = 0; x < 16; x++)
                    {
                        double weave = ((x + y) % 2 == 0 ? 3 : -3) + (Rand() - 0.5) * 5;
                        Pixel(x, y, Rgb(baseColor.R + weave, baseColor.G + weave, baseColor.B + weave));
                    }
                for (int y = 1; y < 16; y += 4) Pixel(0, y, Rgb(baseColor.R - 5, baseColor.G - 5, baseColor.B - 5), 16, 1);
                break;

            case "concrete":
                Fill(baseColor);
                for (int i = 0; i < 56; i++)
                {
                    double shade = Rand() > 0.5 ? 6 : -6;
                    Pixel((int)(Rand() * 16), (int)(Rand() * 16), Rgb(baseColor.R + shade, baseColor.G + shade, baseColor.B + shade));
                }
                break;

            case "stone":
                PaintPixelTexture("#7d8182", "#898d8e", "#707576", 0.19, 0.16);
                for (int i = 0; i < 18; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Rand() > 0.48 ? Read("#898d8e") : Read("#707576"));
                for (int i = 0; i < 5; i++) Pixel((int)(Rand() * 14), (int)(Rand() * 14), Rand() > 0.5 ? Read("#969a9a") : Read("#666b6d"), 2, 1);
                break;

            case "sand":
            case "red_sand":
            {
                bool warmSand = type == "red_sand";
                Color lightSand = Rgb(baseColor.R + 8, baseColor.G + 7, baseColor.B + (warmSand ? 5 : 3));
                Color darkSand = Rgb(baseColor.R - 12, baseColor.G - 10, baseColor.B - (warmSand ? 7 : 9));
                Fill(baseColor);
                for (int i = 0; i < 48; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Rand() > 0.46 ? lightSand : darkSand);
                for (int i = 0; i < 5; i++) Pixel((int)(Rand() * 15), (int)(Rand() * 15), lightSand, 2, 1);
                break;
            }

            case "sandstone":
            {
                for (int y = 0; y < 16; y++)
                {
                    for (int x = 0; x < 16; x++)
                    {
                        double variation = Rand();
                        Pixel(x, y, variation < 0.12 ? Read("#c4af78") : variation > 0.9 ? Read("#dfce9d") : Read("#d3c08c"));
                    }
                    if (y == 4 || y == 10) Pixel(0, y, Read("#b9a16b"), 16, 1);
                    if (y == 5 || y == 11) Pixel(0, y, Read("#dfce9d"), 16, 1);
                }
                for (int i = 0; i < 7; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Read("#c4af78"));
                break;
            }

            case "cobblestone":
            {
                Fill(Read("#4e5253"));
                var stones = new (int X, int Y, int W, int H, string C)[]
                {
                    (1,0,5,4,"#777c7d"), (8,0,7,4,"#85898a"), (0,6,6,4,"#85898a"),
                    (8,6,7,4,"#707576"), (1,12,6,4,"#74797a"), (9,12,6,4,"#85898a")
                };
                for (int i = 0; i < stones.Length; i++)
                {
                    var stone = stones[i]; var c = Read(stone.C);
                    Pixel(stone.X + 1, stone.Y, c, Math.Max(1, stone.W - 2), 1);
                    Pixel(stone.X, stone.Y + 1, c, stone.W, Math.Max(1, stone.H - 2));
                    Pixel(stone.X + 1, stone.Y + stone.H - 1, Read("#5f6465"), Math.Max(1, stone.W - 2), 1);
                    Pixel(stone.X + 1, stone.Y + 1, Read(i % 2 != 0 ? "#8f9494" : "#929696"), Math.Max(1, stone.W - 3), 1);
                    Pixel(stone.X + stone.W - 1, stone.Y + 1, Read("#626768"), 1, Math.Max(1, stone.H - 1));
                    if (stone.W > 4) Pixel(stone.X + 2, stone.Y + 2, Read("#777c7d"), 2, 1);
                }
                break;
            }

            case "andesite":
                PaintPixelTexture("#858b8c", "#929899", "#747a7b", 0.18, 0.13);
                for (int i = 0; i < 20; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Read(Rand() > 0.5 ? "#6e7475" : "#a0a5a5"));
                break;

            case "diorite":
                PaintPixelTexture("#c8c8c1", "#deded6", "#b6b7b1", 0.13, 0.2);
                for (int i = 0; i < 48; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Read(Rand() > 0.52 ? "#a7aaa5" : "#ecebe4"));
                break;

            case "granite":
            {
                PaintPixelTexture("#ad8177", "#bd9285", "#956b63", 0.17, 0.14);
                string[] graniteFlecks = ["#805950", "#d0a092", "#76534d", "#c18b7d"];
                for (int i = 0; i < 38; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Read(graniteFlecks[(int)(Rand() * graniteFlecks.Length)]));
                break;
            }

            case "snow":
            {
                Fill(Read("#edf3f6"));
                for (int i = 0; i < 17; i++)
                {
                    int x = (int)(Rand() * 16), y = (int)(Rand() * 16);
                    Pixel(x, y, Read(Rand() > 0.5 ? "#e1ebf0" : "#f8fafb"), 1, Rand() > 0.8 ? 2 : 1);
                }
                Pixel(2, 3, Read("#dce7ec"), 2, 1);
                Pixel(11, 11, Read("#dce7ec"), 2, 1);
                break;
            }

            case "grass_top":
                PaintPixelTexture("#5f963b", "#6da546", "#548332", 0.14, 0.19);
                for (int i = 0; i < 36; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Read(Rand() > 0.5 ? "#78ad4a" : "#4d7d2e"));
                break;

            case "dirt":
                PaintPixelTexture("#805638", "#916342", "#70492f", 0.18, 0.13);
                for (int i = 0; i < 36; i++) Pixel((int)(Rand() * 16), (int)(Rand() * 16), Read(Rand() > 0.5 ? "#a0714a" : "#674329"));
                for (int i = 0; i < 4; i++) Pixel((int)(Rand() * 14), (int)(Rand() * 14), Read("#9a6a43"), 2, 1);
                break;

            case "grass_side":
                Fill(Read("#805638"));
                for (int y = 4; y < 16; y += 2)
                    for (int x = 0; x < 16; x += 2)
                    {
                        double n = Rand();
                        Pixel(x, y, Read(n > 0.82 ? "#966a45" : n < 0.16 ? "#70492f" : "#805638"), 2, 2);
                    }
                for (int x = 0; x < 16; x++)
                {
                    int edge = 3 + (int)(Rand() * 3);
                    Pixel(x, 0, Read("#4e822f"), 1, edge);
                    if (x % 3 == 0) Pixel(x, edge, Read("#5e9638"));
                }
                for (int i = 0; i < 12; i++) Pixel((int)(Rand() * 16), 5 + (int)(Rand() * 11), Read("#a0714a"));
                break;

            default:
                Fill(baseColor);
                break;
        }

        byte[] bytes = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                Color c = pixels[x, y];
                int i = (y * size + x) * 4;
                bytes[i] = c.B; bytes[i + 1] = c.G; bytes[i + 2] = c.R; bytes[i + 3] = 255;
            }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, bytes, size * 4);
        bitmap.Freeze();
        return bitmap;
    }

}
