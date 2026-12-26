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
                                ShowStatus("Right-click Position 1 and Position 2 before pressing Enter.");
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
                    ApplyHardwareTuning($"{_renderBackend.GpuVendor} {_renderBackend.GpuRenderer}",
                        _renderBackend.VideoMemoryBytes, _renderBackend.IsSoftwareRenderer);
                    if (_graphicsPreset == "Auto" && !_benchmarkRunning)
                        ApplyGraphicsPreset(saveSettings: false);
                    LogRendererLimits();
                }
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

    private void RenderBackend_ViewDistanceLowered(int chunks)
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_renderShutdown.IsCancellationRequested) return;
                HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
                VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
                ShowStatus($"\u26A0 GPU full · view {HorizontalRenderDistanceChunks}");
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
            int clipRightPixels = 0;
            if (SidePanel.Visibility == Visibility.Visible)
            {
                double sideEdgeDip = OpenGlViewport.ActualWidth - SidePanel.Width - SidePanel.Margin.Right - 6;
                Point sideEdge = OpenGlViewport.PointToScreen(new Point(sideEdgeDip, 0));
                clipRightPixels = Math.Clamp((int)Math.Round(bottomRight.X - sideEdge.X), 0, width - 1);
            }
            if (width - clipLeftPixels - clipRightPixels < 160 || height < 120)
            {
                _renderHost.SetVisible(false);
                return;
            }

            _renderHost.SetBounds(left, top, width, height);
            _renderHost.SetClip(clipLeftPixels, clipRightPixels);
            _renderHost.SetVisible(OpenGlViewport.IsVisible &&
                WindowState != System.Windows.WindowState.Minimized && IsVisible);
            UpdateDiagnosticsHudOverlayBounds();
        }
        catch (InvalidOperationException) { }
    }

}
