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

    private void RenderHost_KeyPressed(OpenTK.Windowing.GraphicsLibraryFramework.Keys key, bool isRepeat)
    {
        if (isRepeat) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished ||
                    _renderShutdown.IsCancellationRequested || !_editorStateInitialized ||
                    _interactiveMenuOpen)
                    return;

                if (key is >= OpenTK.Windowing.GraphicsLibraryFramework.Keys.D1
                    and <= OpenTK.Windowing.GraphicsLibraryFramework.Keys.D9)
                {
                    SelectHotbarSlot(key - OpenTK.Windowing.GraphicsLibraryFramework.Keys.D1);
                    return;
                }

                switch (key)
                {
                    case OpenTK.Windowing.GraphicsLibraryFramework.Keys.R:
                    case OpenTK.Windowing.GraphicsLibraryFramework.Keys.F:
                        TransformPlacement(flip: key == OpenTK.Windowing.GraphicsLibraryFramework.Keys.F);
                        break;
                    case OpenTK.Windowing.GraphicsLibraryFramework.Keys.L:
                        ToggleAxisLock();
                        break;
                    case OpenTK.Windowing.GraphicsLibraryFramework.Keys.Backspace:
                    case OpenTK.Windowing.GraphicsLibraryFramework.Keys.Delete:
                        if (BuildModeRules.UsesRegionSelection(_editorMode) &&
                            _selectionA is not null && _selectionB is not null)
                            DeleteSelectedArea();
                        break;
                    case OpenTK.Windowing.GraphicsLibraryFramework.Keys.Enter:
                        if (_isInteractive && _editorMode == "Selection")
                        {
                            if (_selectionA is Cell && _selectionB is Cell)
                                ApplySelection_Click(this, new RoutedEventArgs());
                            else
                                ShowStatus("Pick 2 corners");
                        }
                        break;
                }
            }));
        }
        catch (InvalidOperationException) { }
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
        if (!IsFirstPersonPointerSourceActive(PointerButtonInputSource.NativeRenderer)) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_renderShutdown.IsCancellationRequested) return;

                if (!IsFirstPersonPointerSourceActive(PointerButtonInputSource.NativeRenderer)) return;
                if (pressed) NoteMouse();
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
                    WorldView_MouseDownCore(mapped, point, nativeInput: true,
                        inputSource: PointerButtonInputSource.NativeRenderer);
                else
                    WorldView_MouseUpCore(mapped, point, nativeInput: true,
                        inputSource: PointerButtonInputSource.NativeRenderer);

                RestoreInteractivePointerLockAfterButtonInput();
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
        RecordFpsFrame();
        if (Interlocked.Exchange(ref _renderMetricsDispatchPending, 1) != 0) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref _renderMetricsDispatchPending, 0);
                if (_renderShutdown.IsCancellationRequested || Dispatcher.HasShutdownStarted) return;
                Interlocked.Exchange(ref _lastRenderTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
                UpdateDiagnosticsHudIfDue();
                if (!_gpuTuned && !_renderBackend.IsInitializationPending)
                {
                    _gpuTuned = true;
                    MemoryBudget.Changed += MemoryBudget_Changed;
                    ApplyHardwareTuning($"{_renderBackend.GpuVendor} {_renderBackend.GpuRenderer}",
                        _renderBackend.VideoMemoryBytes, _renderBackend.IsSoftwareRenderer);
                    if (_graphicsPreset == "Auto" && !_benchmarkRunning)
                        ApplyGraphicsPreset(saveSettings: false);
                    LogRendererLimits();
                }
                if (!_softwareGpuWarningShown && _renderBackend.IsSoftwareRenderer)
                {
                    _softwareGpuWarningShown = true;
                    ShowStatus("Software GPU");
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

    /// <summary>
    /// The renderer no longer has these chunks. At the smallest radius a chunk that is
    /// still in range stays known, or it would be built and dropped again for ever; it is
    /// tried again once something changes (RetryRefusedChunks).
    /// </summary>
    // Chunks built as triangles because their ray data did not fit.
    private readonly HashSet<RenderChunkKey> _rayFallbackChunks = new();

    private void RayFallback_Requested()
    {
        try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RebuildRayFallbackChunks)); }
        catch (InvalidOperationException) { }
    }

    private void RebuildRayFallbackChunks()
    {
        if (_renderShutdown.IsCancellationRequested) return;
        bool any = false;
        while (RayFallback.TryTake(out var chunk))
        {
            var key = new RenderChunkKey(chunk.X, chunk.Y, chunk.Z);
            if (!_chunkMeshesKnown.Contains(key) && !_chunkBuildCancellations.ContainsKey(key)) continue;
            _rayFallbackChunks.Add(key);
            _meshCache.Remove(CacheKey(key));
            if (_chunkMeshesKnown.Remove(key)) _chunkMeshesStale.Add(key);
            _urgentChunkBuilds.Add(key);
            any = true;
        }
        if (!any) return;
        _chunkBuildQueueDirty = true;
        DrainUrgentChunkBuilds();
    }

    private void ForgetEvictedChunks(IReadOnlyList<(int X, int Y, int Z)> evicted)
    {
        Point3D camera = GetBuildPriorityCameraPosition();
        int x = (int)Math.Floor(camera.X / RenderChunkSize), y = (int)Math.Floor(camera.Y / RenderChunkSize),
            z = (int)Math.Floor(camera.Z / RenderChunkSize);
        foreach (var (cx, cy, cz) in evicted)
        {
            var key = new RenderChunkKey(cx, cy, cz);
            bool inRequestedRange = IsChunkWithinRenderRange(key, x, y, z,
                HorizontalRenderDistanceChunks, VerticalRenderDistanceChunks);
            ChunkLifecycleRecorder.Record("gpu-evicted", (cx, cy, cz),
                detail: $"inRequestedRange={inRequestedRange}; known={_chunkMeshesKnown.Contains(key)}");
            if (!inRequestedRange)
            {
                RemoveChunkVisual(key, invalidateViewport: false);
            }
            else if (_chunkMeshesKnown.Contains(key))
            {
                // Do not immediately rebuild a chunk that the GPU just refused. That
                // creates an upload/evict/rebuild loop and makes distant chunks flicker.
                // Keep its CPU-known marker until capacity, view range, or camera position
                // changes enough to justify another attempt.
                _chunkMeshesRefused.Add(key);
                SetChunkBytes(key, 0);
            }
        }
    }

    // A lowered or recovered view radius needs chunks streamed although nothing moved.
    private void MemoryBudget_Changed()
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_renderShutdown.IsCancellationRequested) return;
                if (MemoryBudget.Pressure == MemoryPressure.Normal)
                    RetryRefusedChunks();
                _chunkBuildQueueDirty = true;
                UpdateChunkVisibility();
            }));
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>Written once per start, to explain what a weak machine was given.</summary>
    private void LogRendererLimits()
    {
        try
        {
            string logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoxelForge");
            Directory.CreateDirectory(logDirectory);
            File.WriteAllText(Path.Combine(logDirectory, "renderer.log"),
                $"[{DateTimeOffset.Now:O}] {_renderBackend.GpuVendor} {_renderBackend.GpuRenderer}{Environment.NewLine}" +
                $"{_renderBackend.GraphicsCapabilitiesSummary}{Environment.NewLine}" +
                $"tier {_hardwareTuning.Tier} | GPU budget {MemoryBudget.GpuLimitBytes >> 20} MB{Environment.NewLine}");
        }
        catch { }
    }

    private int _shownGpuCap = int.MaxValue;

    private void RenderBackend_ViewDistanceLowered(int chunks, IReadOnlyList<(int X, int Y, int Z)> evicted)
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_renderShutdown.IsCancellationRequested) return;
                HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
                VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
                // Unlimited here means only cached chunks were dropped.
                if (chunks != int.MaxValue && chunks != _shownGpuCap) ShowStatus("GPU full");
                _shownGpuCap = chunks;
                ForgetEvictedChunks(evicted);
                NoteGpuFull(chunks);
                _chunkBuildQueueDirty = true;
                UpdateChunkVisibility(true);
            }));
        }
        catch (InvalidOperationException) { }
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
                System.Diagnostics.Trace.WriteLine($"Renderer failed: {exception}");
                ShowStatus("3D view failed");
                _statusToastTimer.Stop(); // the view stays dead, so the message stays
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
                    ShowStatus("Graphics closed");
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
        if (!IsLoaded || OpenGlViewport is null) return;
        try
        {
            // The panels sit beside the viewport cell, so the GL window simply fills it.
            double widthDip = Math.Max(1, OpenGlViewport.ActualWidth);
            double heightDip = Math.Max(1, OpenGlViewport.ActualHeight);
            _rendererViewportLeftDip = 0;
            _rendererViewportWidthDip = widthDip;
            _rendererViewportHeightDip = heightDip;
            Point topLeft = OpenGlViewport.PointToScreen(new Point(0, 0));
            Point bottomRight = OpenGlViewport.PointToScreen(new Point(widthDip, heightDip));
            int width = Math.Max(1, (int)Math.Round(bottomRight.X - topLeft.X));
            int height = Math.Max(1, (int)Math.Round(bottomRight.Y - topLeft.Y));
            if (width < 160 || height < 120)
            {
                _renderHost.SetVisible(false);
                return;
            }

            _renderHost.SetBounds((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y), width, height);
            _renderHost.SetVisible(OpenGlViewport.IsVisible &&
                WindowState != System.Windows.WindowState.Minimized && IsVisible);
            UpdateDiagnosticsHudOverlayBounds();
        }
        catch (InvalidOperationException) { }
    }

}
