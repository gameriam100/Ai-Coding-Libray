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
    private const int WmDpiChanged = 0x02E0;
    private const int WmDisplayChange = 0x007E;
    private HwndSource? _windowMessageSource;
    private HwndSourceHook? _windowMessageHook;

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        InitializeRawMouseInput();
        IntPtr handle = new WindowInteropHelper(this).Handle;
        _windowMessageSource = HwndSource.FromHwnd(handle);
        _windowMessageHook = WindowMessageHook;
        _windowMessageSource?.AddHook(_windowMessageHook);
    }

    private IntPtr WindowMessageHook(
        IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDpiChanged || message == WmDisplayChange)
        {
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                    UpdateNativeRendererBounds();
                    ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
                }));
            }
            catch (InvalidOperationException) { }
        }

        return IntPtr.Zero;
    }

    private void DetachWindowMessageHook()
    {
        if (_windowMessageSource is not null && _windowMessageHook is not null)
            _windowMessageSource.RemoveHook(_windowMessageHook);
        _windowMessageHook = null;
        _windowMessageSource = null;
    }

    private bool TryGetFirstPersonPointerClipBounds(
        out PointerClipBounds bounds, out int win32ErrorCode)
    {
        if (_renderHost.TryGetClientScreenBounds(
            out int left, out int top, out int right, out int bottom, out win32ErrorCode))
        {
            bounds = new PointerClipBounds(left, top, right, bottom);
            return true;
        }

        // If the native child HWND is unavailable, use the last WPF-computed
        // physical screen bounds. This keeps the WPF input fallback confined too.
        if (_renderHost.TryGetRequestedScreenBounds(
            out left, out top, out right, out bottom))
        {
            win32ErrorCode = 0;
            bounds = new PointerClipBounds(left, top, right, bottom);
            return true;
        }

        bounds = default;
        return false;
    }

    private void SetFirstPersonCursorHidden(bool hidden)
    {
        _renderHost.SetCursorHidden(hidden);
        OpenGlViewport.Cursor = hidden ? Cursors.None : Cursors.Arrow;
        Mouse.OverrideCursor = hidden ? Cursors.None : null;
    }

    private void PointerLockController_FailureRecorded(PointerLockFailure failure)
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                ShowStatus($"First-person cursor lock failed: {failure.Operation} (Win32 error {failure.Win32ErrorCode}).");
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        UpdateNativeRendererBounds();
        UpdateNativeRendererVisibility();
        if (WindowState == System.Windows.WindowState.Minimized)
        {
            FinalizePointerInteractions();
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
        }

        ApplyInteractivePointerState(
            focusViewport: false,
            recenterPointer: WindowState != System.Windows.WindowState.Minimized);
    }

    private void Window_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        bool visible = e.NewValue is true;
        if (!visible)
        {
            FinalizePointerInteractions();
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
        }

        UpdateNativeRendererBounds();
        UpdateNativeRendererVisibility();
        ApplyInteractivePointerState(focusViewport: false, recenterPointer: visible);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // Keep the entire title bar and system buttons inside the usable desktop area,
        // even when the monitor is shorter than the design-time window size.
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 32));
        Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 32));
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;
        WindowState = WindowState.Normal;

        UpdateStats();
        UpdateCamera();
        if (_editorStateInitialized) UpdateChunkVisibility(true);
        UpdateResourceMonitorLifecycle();
        RequestViewportRender();
        OpenGlViewport.Focus();
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        // Frame pacing is controlled only by the user's FPS setting.
    }

    private readonly System.Diagnostics.Stopwatch _shutdownClock = new();
    private readonly StringBuilder _shutdownTimings = new();

    private void BeginCloseFeedback()
    {
        if (_shutdownClock.IsRunning) return;
        _shutdownClock.Start();
        // WPF does not allow Hide() while the Closing event is still running.
        Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (Volatile.Read(ref _applicationShutdownState) != 2) Hide();
        }));
    }

    private void MarkShutdownStep(string step) =>
        _shutdownTimings.AppendLine($"{_shutdownClock.ElapsedMilliseconds,6} ms  {step}");

    private void WriteShutdownTimings()
    {
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(Path.Combine(AppDataFolder, "shutdown-timing.log"), _shutdownTimings.ToString());
        }
        catch { }
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        int applicationShutdown = Volatile.Read(ref _applicationShutdownState);
        if (applicationShutdown == 1)
        {
            e.Cancel = true;
            return;
        }
        if (applicationShutdown == 2)
            return;

        BeginCloseFeedback();

        int graphicsShutdown = Volatile.Read(ref _graphicsShutdownState);
        if (graphicsShutdown == 1)
        {
            e.Cancel = true;
            return;
        }
        if (graphicsShutdown == 0 && _openGlAvailable && _renderCoordinator.ContextOwnerThreadId != 0)
        {
            e.Cancel = true;
            if (Interlocked.CompareExchange(ref _graphicsShutdownState, 1, 0) == 0)
            {
                _renderCoordinator.RequestGraphicsShutdown();
                _renderHost.RequestClose();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350).ConfigureAwait(false);
                    if (Interlocked.CompareExchange(ref _graphicsShutdownState, 3, 1) == 1)
                    {
                        try
                        {
                            await Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished) Close();
                            }), DispatcherPriority.Send).Task.ConfigureAwait(false);
                        }
                        catch { }
                    }
                });
            }
            return;
        }

        e.Cancel = true;
        if (Interlocked.CompareExchange(ref _applicationShutdownState, 1, 0) != 0)
            return;
        MarkShutdownStep("graphics wait finished");

        try
        {
            await CompleteWindowShutdownAsync();
            Volatile.Write(ref _applicationShutdownState, 2);
            Close();
        }
        catch (Exception exception)
        {
            ShowStatus($"Shutdown encountered an error: {exception.Message}");
            Volatile.Write(ref _applicationShutdownState, 2);
            Close();
        }
    }

    private async Task CompleteWindowShutdownAsync()
    {
        CancelConnectedPreviewRequest();
        ShutdownBenchmarkSuite();
        PlayerMotionSnapshot? finalMotion = StopMovementFrames(retainLatestCamera: true);
        if (finalMotion is PlayerMotionSnapshot latestMotion)
        {
            _cameraEye = latestMotion.Eye;
            _yaw = latestMotion.Yaw;
            _pitch = latestMotion.Pitch;
            UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        }

        // Finish a Connected Blocks click that was already accepted before closing.
        // Its result must land before pending edits are drained and the final world is captured.
        if (_connectedActionTask is Task connectedAction)
            await connectedAction;
        FinalizePointerInteractions();
        while (_placeQueue.Count > 0)
        {
            FlushEditQueue(_placeQueue, place: true, immediateBuild: false);
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
        while (_breakQueue.Count > 0)
        {
            FlushEditQueue(_breakQueue, place: false, immediateBuild: false);
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
        FlushPendingEditChunkChanges(force: true);
        MarkShutdownStep("pending edits finished");

        _resourceMetricsTimer.Stop();
        _systemResourceMonitor?.Dispose();
        _systemResourceMonitor = null;
        _rawMouseInput.Dispose();
        _diagnosticsHudOverlay.Dispose();
        DetachWindowMessageHook();
        ApplyInteractivePointerState(focusViewport: false, recenterPointer: false, forceUnlocked: true);
        _pointerLockController.Dispose();
        _editTimer.Stop();
        _particleTimer.Stop();
        _autosaveTimer.Stop();
        _chunkBuildDebounceTimer.Stop();
        _chunkStreamingTimer.Stop();

        // Cancel an idle autosave at its next checkpoint so shutdown can write one
        // final, current manifest instead of waiting for a potentially large save.
        _renderShutdown.Cancel();
        while (_autosaveInProgress)
            await Task.Delay(10);
        MarkShutdownStep("monitoring, input and autosave wait finished");

        _particles.Clear();
        _renderBackend.SetParticles(Array.Empty<ParticleInstance>());
        _renderBackend.RenderWorkReady -= RenderBackend_RenderWorkReady;
        _renderHost.Dispose();
        if (_renderHost.IsRenderThreadStopped)
            _renderBackend.Dispose();
        MarkShutdownStep("renderer disposed");
        _orbitCameraUpdateTimer.Stop();
        _orbitCameraUpdatePending = false;
        StopDispatcherLatencyProbe();
        _dispatcherLatencyProbe.Dispose();
        _workerSchedulerWindowTimer.Stop();
        _performancePhases.SetEnabled(false);
        _positionalAudio?.Dispose();
        _positionalAudio = null;
        MarkShutdownStep("audio disposed");

        _settingsSaveTimer.Stop();
        _statusToastTimer.Stop();
        if (_isInteractive) ExitInteractiveMode();
        MarkShutdownStep("shutdown complete");
        WriteShutdownTimings();
    }

    private void ShowStatus(string message)
    {
        StatusToastText.Text = message;
        StatusToast.Visibility = Visibility.Visible;
        _statusToastTimer.Stop();
        _statusToastTimer.Start();
    }

    private static string SafeFileName(string value)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
        return string.IsNullOrWhiteSpace(value) ? "VoxelForge" : value;
    }

}
