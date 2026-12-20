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
        _displayRefreshRate = GetDisplayRefreshRate();
        _displayRefreshRateInitialized = true;
        UpdateFramePacingSettings();
        StartViewportCompositionLoop();
        RequestViewportRender();
        OpenGlViewport.Focus();
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded || WindowState == System.Windows.WindowState.Minimized)
            return;

        int refreshRate = GetDisplayRefreshRate();
        if (_displayRefreshRateInitialized && refreshRate == _displayRefreshRate)
            return;

        _displayRefreshRate = refreshRate;
        _displayRefreshRateInitialized = true;
        UpdateFramePacingSettings();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        int shutdownState = Volatile.Read(ref _graphicsShutdownState);
        if (shutdownState == 1)
        {
            e.Cancel = true;
            return;
        }
        if (shutdownState == 0 && _openGlAvailable && _renderCoordinator.ContextOwnerThreadId != 0)
        {
            e.Cancel = true;
            if (Interlocked.CompareExchange(ref _graphicsShutdownState, 1, 0) == 0)
            {
                _renderCoordinator.RequestGraphicsShutdown();
                OpenGlViewport?.InvalidateVisual();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(900).ConfigureAwait(false);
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

        StopViewportCompositionLoop();
        ShutdownBenchmarkSuite();
        StopMovementFrames();
        _renderShutdown.Cancel();
        _rawMouseInput.Dispose();
        ReleaseCursorClip();
        Mouse.OverrideCursor = null;
        StopMovementFrames(); _editTimer.Stop(); _particleTimer.Stop(); _autosaveTimer.Stop(); _chunkBuildDebounceTimer.Stop(); _chunkStreamingTimer.Stop();
        _particles.Clear();
        _renderBackend.SetParticles(Array.Empty<ParticleInstance>());
        _renderBackend.RenderWorkReady -= RenderBackend_RenderWorkReady;
        _renderBackend.Dispose();
        _orbitCameraUpdateTimer.Stop();
        _orbitCameraUpdatePending = false;
        StopDispatcherLatencyProbe();
        _dispatcherLatencyProbe.Dispose();
        _workerSchedulerWindowTimer.Stop();
        _performancePhases.SetEnabled(false);
        _positionalAudio?.Dispose();
        _positionalAudio = null;
        if (_editorStateInitialized)
        {
            SaveProjectToAutosave();
            SaveQuickAccess();
            PersistWaypoints();
        }
        _settingsSaveTimer.Stop();
        _statusToastTimer.Stop();
        SaveUserSettingsNow();
        if (_isInteractive) ExitInteractiveMode();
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
