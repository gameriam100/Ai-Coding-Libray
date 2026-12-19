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
        _renderChunksEnabled = RenderChunksBox.IsChecked == true;
        _chunkRegionCullingEnabled = ChunkRegionCullingBox.IsChecked == true;
        _chunkFrustumCullingEnabled = ChunkFrustumCullingBox.IsChecked == true;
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
            _cpuWorkerScheduler.SetFixedLimit(_cpuWorkerScheduler.RecommendedLimit);
        _emergencyFallbackEnabled = EmergencyFallbackBox.IsChecked == true;
        if (!_emergencyFallbackEnabled)
            _emergencyQualityFallbackActive = false;
        UpdateResourceMonitorLifecycle();
        if (meshingChanged) RebuildWorldVisuals();
        OpenGlViewport?.InvalidateVisual();
        SaveUserSettings();
    }

    private void RamLimitSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _ramLimitGb = Math.Clamp((int)Math.Round(RamLimitSlider.Value), 1, 10);
        RamLimitValue.Text = $"{_ramLimitGb} GB";
        SaveUserSettings();
        ShowStatus($"RAM limit saved: {_ramLimitGb} GB managed heap. Restart VoxelForge to apply.");
    }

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
        OpenGlViewport?.InvalidateVisual();
        SaveUserSettings();
    }

    private void RenderResolutionScale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || RenderResolutionScaleBox.SelectedItem is not ComboBoxItem item) return;
        _renderResolutionScale = item.Tag?.ToString() switch
        {
            "1" => 1.0,
            "0.75" => 0.75,
            _ => 0.5
        };
        RenderResolutionStatusText.Text = $"{_renderResolutionScale * 100:0}% · Full-size picking";
        OpenGlViewport?.InvalidateVisual();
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
        RenderDistanceValue.Text = $"{chunks} chunks";
        if (_perspectiveCamera is not null)
            _perspectiveCamera.FarPlaneDistance = Math.Max(512, _renderDistanceBlocks * 2.5);
        _chunkBuildQueueDirty = true;
        UpdateChunkVisibility(true);
        OpenGlViewport?.InvalidateVisual();
        SaveUserSettings();
    }

    private void AntiAliasing_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || AntiAliasingBox.SelectedItem is not ComboBoxItem item ||
            !int.TryParse(item.Tag?.ToString(), out int samples)) return;
        _antiAliasingSamples = samples;
        AntiAliasingStatusText.Text = $"{(samples == 0 ? "Off" : $"{samples}× MSAA")} · Restart to apply";
        SaveUserSettings();
    }

    private static readonly int[] FrameRateOptions = [24, 30, 50, 60, 128, 0];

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

    private double GetEffectiveFrameIntervalSeconds()
    {
        int selectedLimit = _maxFrameRate;
        if (selectedLimit <= 0) return 0;

        // WPF owns presentation when VSync is enabled. A second software timer
        // would drift against composition and can cause missed display intervals.
        if (_verticalSyncEnabled) return 0;

        return 1.0 / selectedLimit;
    }

    private void UpdateFramePacingSettings()
    {
        Interlocked.Exchange(ref _lastRenderTimestamp, 0);
        _renderRequestDeferred = false;
        _renderPacingTimer.Stop();
        if (!_displayRefreshRateInitialized && IsLoaded)
        {
            _displayRefreshRate = GetDisplayRefreshRate();
            _displayRefreshRateInitialized = true;
        }
        string limitLabel = _maxFrameRate <= 0 ? "Unlimited" : $"{_maxFrameRate} FPS";
        FramePacingStatusText.Text = _verticalSyncEnabled
            ? $"VSync · {_displayRefreshRate} Hz · software FPS cap ignored"
            : $"VSync off · software cap {limitLabel}";
        OpenGlViewport?.InvalidateVisual();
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

}
