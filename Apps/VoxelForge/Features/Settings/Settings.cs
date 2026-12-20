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
    private void RenderTestOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _renderSkyEnabled = RenderSkyBox.IsChecked == true;
        _renderVoidEnabled = RenderVoidBox.IsChecked == true;
        _renderFloorEnabled = RenderFloorBox.IsChecked == true;
        _renderGridEnabled = RenderGridPassBox.IsChecked == true;
        bool wasChunkRenderingEnabled = _renderChunksEnabled;
        _renderChunksEnabled = RenderChunksBox.IsChecked == true;
        _gridRegionCacheEnabled = GridRegionCacheBox.IsChecked == true;
        _pixelCrispUpscalingEnabled = PixelCrispUpscalingBox.IsChecked == true;
        bool meshingChanged = _greedyMeshingEnabled != (GreedyMeshingBox.IsChecked == true) ||
            _blockFaceCullingEnabled != (BlockFaceCullingBox.IsChecked == true) ||
            _blockAmbientOcclusionEnabled != (BlockAmbientOcclusionBox.IsChecked == true) ||
            _blockSunlightShadingEnabled != (BlockSunlightShadingBox.IsChecked == true);
        _greedyMeshingEnabled = GreedyMeshingBox.IsChecked == true;
        _blockFaceCullingEnabled = BlockFaceCullingBox.IsChecked == true;
        _blockAmbientOcclusionEnabled = BlockAmbientOcclusionBox.IsChecked == true;
        _blockSunlightShadingEnabled = BlockSunlightShadingBox.IsChecked == true;
        _blockAtmosphericFadeEnabled = BlockAtmosphericFadeBox.IsChecked == true;
        _nearestBlockTexturesEnabled = NearestBlockTexturesBox.IsChecked == true;
        _renderParticlesEnabled = RenderParticlesBox.IsChecked == true;
        _renderEditorOverlaysEnabled = RenderEditorOverlaysBox.IsChecked == true;
        _adaptiveMeshWorkersEnabled = AdaptiveMeshWorkersBox.IsChecked == true;
        if (!_adaptiveMeshWorkersEnabled)
            _cpuWorkerScheduler.SetFixedLimit(_resourceBudget.MaxMeshWorkers);
        _emergencyFallbackEnabled = EmergencyFallbackBox.IsChecked == true;
        if (!_emergencyFallbackEnabled)
            _emergencyQualityFallbackActive = false;
        UpdateResourceMonitorLifecycle();
        if (meshingChanged) RebuildWorldVisuals();
        if (wasChunkRenderingEnabled != _renderChunksEnabled)
        {
            if (_renderChunksEnabled)
            {
                _chunkBuildQueueDirty = true;
                Interlocked.Exchange(ref _nextChunkStreamDispatchTimestamp, 0);
                UpdateChunkVisibility(true);
            }
            else
            {
                _chunkStreamingTimer.Stop();
            }
        }
        RequestViewportRender();
        SaveUserSettings();
    }

    private void ResourceUseSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        int index = Math.Clamp((int)Math.Round(ResourceUseSlider.Value), 0, ResourceUseOptions.Length - 1);
        int next = ResourceUseOptions[index];
        if (_resourceUsePercent == next) return;
        _resourceUsePercent = next;
        ApplyResourceUseProfile();
        SaveUserSettings();
        ShowStatus($"Resource budget set to {next}% · {_resourceBudget.MaxMeshWorkers} mesh workers max");
    }

    private void ApplyResourceUseProfile(bool updateWorld = true)
    {
        if (!ResourceUseOptions.Contains(_resourceUsePercent))
            _resourceUsePercent = CpuHardware.RecommendedResourceUsePercent;
        _resourceBudget = CpuHardware.CreateResourceBudget(_resourceUsePercent);
        MemoryBudget.Configure(_resourceBudget);
        _cpuWorkerScheduler.ApplyResourceBudget(_resourceBudget.MaxMeshWorkers);
        if (!_adaptiveMeshWorkersEnabled)
            _cpuWorkerScheduler.SetFixedLimit(_resourceBudget.MaxMeshWorkers);

        if (ResourceUseValue is not null)
            ResourceUseValue.Text = $"{_resourceUsePercent}% · {GetResourceUseName(_resourceUsePercent)}";
        if (ResourceHardwareSummary is not null)
            ResourceHardwareSummary.Text = $"{CpuHardware.ToDisplayString()}\nBudget: " +
                $"{_resourceBudget.MaxMeshWorkers} mesh workers · {_resourceBudget.MaxLoadsInFlight} chunk loads · " +
                $"{_resourceBudget.MaxChunkUploadsPerFrame} uploads/frame";

        if (updateWorld && _openGlAvailable && _editorStateInitialized && _renderChunksEnabled)
        {
            _chunkBuildQueueDirty = true;
            Interlocked.Exchange(ref _nextChunkStreamDispatchTimestamp, 0);
            UpdateChunkVisibility(true);
        }
        RequestViewportRender();
    }

    private static string GetResourceUseName(int percent) => percent switch
    {
        10 => "Low",
        30 => "Medium",
        50 => "High",
        _ => "Auto"
    };

    private void UpdateResourceMonitorLifecycle()
    {
        bool shouldSample = _benchmarkRunning;
        if (!shouldSample)
        {
            _resourceMetricsTimer.Stop();
            _systemResourceMonitor?.Dispose();
            _systemResourceMonitor = null;
            return;
        }
        if (_systemResourceMonitor is null)
        {
            _systemResourceMonitor = new SystemResourceMonitor(gpuEnabled: true);
            _systemResourceMonitor.Start();
        }
        if (!_resourceMetricsTimer.IsEnabled) _resourceMetricsTimer.Start();
    }

    private void GridSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _showEditorGrid = ShowEditorGridBox.IsChecked == true;
        if (GridDetailBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int detail))
            _gridDetail = Math.Clamp(detail, 0, 2);
        RequestViewportRender();
        SaveUserSettings();
    }

    private void RenderResolutionScale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || RenderResolutionScaleBox.SelectedItem is not ComboBoxItem item) return;
        _renderResolutionScale = item.Tag?.ToString() switch
        {
            "1" => 1.0,
            _ => 0.5
        };
        RenderResolutionStatusText.Text = $"{_renderResolutionScale * 100:0}% · Full-size picking";
        RequestViewportRender();
        SaveUserSettings();
    }

    private void MoveSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _moveSpeed = MoveSpeedSlider.Value;
        MoveSpeedValue.Text = $"{_moveSpeed:0.0}×";
        SaveUserSettings();
    }
    private void SensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _mouseSensitivity = Math.Clamp(SensitivitySlider.Value, 0, 1);
        SensitivityValue.Text = $"{Math.Round(_mouseSensitivity * 200):0}%";
        SaveUserSettings();
    }

    private void VSync_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _verticalSyncEnabled = VSyncBox.IsChecked == true;
        UpdateFramePacingSettings();
        SaveUserSettings();
    }

    private void FrameRateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        int index = Math.Clamp((int)Math.Round(FrameRateSlider.Value), 0, 5);
        _maxFrameRate = FrameRateOptions[index];
        FrameRateValue.Text = _maxFrameRate == 0 ? "Unlimited" : $"{_maxFrameRate} FPS";
        UpdateFramePacingSettings();
        SaveUserSettings();
    }

    private void RenderDistanceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        int chunks = Math.Clamp((int)Math.Round(RenderDistanceSlider.Value), MinRenderDistanceChunks, MaxRenderDistanceChunks);
        _renderDistanceBlocks = chunks * RenderChunkSize;
        _chunkBuildQueueDirty = true;
        Interlocked.Exchange(ref _nextChunkStreamDispatchTimestamp, 0);
        UpdateChunkVisibility(true);
        UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        RenderDistanceValue.Text = $"{RenderDistanceChunks} chunks";
        RequestViewportRender();
        SaveUserSettings();
    }

    private void AntiAliasing_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || AntiAliasingBox.SelectedItem is not ComboBoxItem item ||
            !int.TryParse(item.Tag?.ToString(), out int samples)) return;
        _antiAliasingSamples = samples;
        AntiAliasingStatusText.Text = string.Empty;
        AntiAliasingStatusText.Visibility = Visibility.Collapsed;
        SaveUserSettings();
    }

    private static readonly int[] FrameRateOptions = [24, 30, 50, 60, 120, 0];

    private int GetDisplayRefreshRate()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return 60;

            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return 60;

            var monitorInfo = new MonitorInfoEx
            {
                Size = Marshal.SizeOf<MonitorInfoEx>(),
                DeviceName = string.Empty
            };
            if (!GetMonitorInfo(monitor, ref monitorInfo) || string.IsNullOrWhiteSpace(monitorInfo.DeviceName))
                return 60;

            var devMode = new NativeDevMode
            {
                Size = (ushort)Marshal.SizeOf<NativeDevMode>(),
                DeviceName = string.Empty,
                FormName = string.Empty
            };
            if (!EnumDisplaySettings(monitorInfo.DeviceName, EnumCurrentSettings, ref devMode))
                return 60;

            int refresh = (int)devMode.DisplayFrequency;
            return refresh is >= 24 and <= 1000 ? refresh : 60;
        }
        catch
        {
            return 60;
        }
    }

    private int GetEffectiveFrameRateLimit()
    {
        int refreshRate = Math.Clamp(_displayRefreshRate, 24, 1000);
        return _maxFrameRate <= 0 ? refreshRate : Math.Min(_maxFrameRate, refreshRate);
    }

    private void UpdateFramePacingSettings()
    {
        Interlocked.Exchange(ref _lastRenderTimestamp, 0);
        Interlocked.Exchange(ref _compositionFrameAccumulator, 0);
        if (!_displayRefreshRateInitialized && IsLoaded)
        {
            _displayRefreshRate = GetDisplayRefreshRate();
            _displayRefreshRateInitialized = true;
        }
        int refresh = Math.Clamp(_displayRefreshRate, 24, 1000);
        int effective = GetEffectiveFrameRateLimit();
        FramePacingStatusText.Text = _maxFrameRate > refresh
            ? $"Display refresh: {refresh} Hz · effective cap: {effective} FPS"
            : _maxFrameRate == 50 && refresh == 60
                ? "50 FPS target on 60 Hz display · refresh cadence is distributed"
                : $"Display refresh: {refresh} Hz · effective cap: {effective} FPS";
        FramePacingStatusText.Visibility = Visibility.Visible;
        RequestViewportRender();
    }
    private void FovSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _fieldOfView = FovSlider.Value;
        FovValue.Text = $"{_fieldOfView:0}°";
        if (!_twoDMode) UpdateCamera();
        SaveUserSettings();
    }
    private void BlockRangeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _blockRange = Math.Round(BlockRangeSlider.Value);
        BlockRangeValue.Text = $"{_blockRange:0} blocks";
        SaveUserSettings();
    }
    private void InfiniteRange_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _infiniteRange = InfiniteRangeBox.IsChecked == true;
        BlockRangeSlider.IsEnabled = !_infiniteRange;
        SaveUserSettings();
    }
    private void NoClip_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _noClip = NoClipBox.IsChecked == true;
        SaveUserSettings();
    }
    private void TwoDMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _twoDMode = TwoDModeBox.IsChecked == true;
        if (_twoDMode && _isInteractive) ExitInteractiveMode();
        UpdateCamera();
        UpdatePreview(_lastPreviewPoint);
        SaveUserSettings();
    }


    private void SkyTimeUiTimer_Tick(object? sender, EventArgs e)
    {
        double? time = _renderBackend.GetSkyTime();
        if (time is null) return;
        double hours = time.Value * 24.0;
        SkyTimeValue.Text = $"{(int)hours:00}:{(int)Math.Floor((hours - Math.Floor(hours)) * 60):00}";
        if (!SkyTimeSlider.IsMouseCaptureWithin)
        {
            _updatingSkyTimeUi = true;
            SkyTimeSlider.Value = hours >= 24 ? 0 : hours;
            _updatingSkyTimeUi = false;
        }
    }

    private void SkyTimeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSkyTimeUi || _suppressUiEvents || !IsLoaded) return;
        _renderBackend.SetSkyTime(Math.Clamp(SkyTimeSlider.Value / 24.0, 0.0, 0.999999));
        SkyTimeUiTimer_Tick(this, EventArgs.Empty);
    }

    private void SkyTimePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !double.TryParse(button.Tag?.ToString(),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double phase)) return;
        _renderBackend.SetSkyTime(phase);
        SkyTimeUiTimer_Tick(this, EventArgs.Empty);
    }

    private void SkyTimeSpeed_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || SkyTimeSpeedBox.SelectedItem is not ComboBoxItem item ||
            !double.TryParse(item.Tag?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double speed)) return;
        _renderBackend.SetSkyTimeSpeed(speed);
    }
}
