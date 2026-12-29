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
    private void SettingsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string page)
            ShowSettingsPage(page);
    }

    private void ShowSettingsMenu()
    {
        _activeSettingsPage = "menu";
        SettingsCategoryMenu.Visibility = Visibility.Visible;
        SettingsGraphicsSection.Visibility = Visibility.Collapsed;
        SettingsFeaturesSection.Visibility = Visibility.Collapsed;
        SettingsTimeSection.Visibility = Visibility.Collapsed;
        SettingsControlsSection.Visibility = Visibility.Collapsed;
        SettingsWorldSection.Visibility = Visibility.Collapsed;
        SettingsEffectsSection.Visibility = Visibility.Collapsed;
        SettingsAttributionSection.Visibility = Visibility.Collapsed;
        BackMenuButton.Content = "Back";
        PaneTitle.Text = "Settings";
        SaveUserSettings();
    }

    private void ShowSettingsPage(string page)
    {
        _activeSettingsPage = page;
        SettingsCategoryMenu.Visibility = Visibility.Collapsed;
        SettingsGraphicsSection.Visibility = page == "graphics" ? Visibility.Visible : Visibility.Collapsed;
        SettingsFeaturesSection.Visibility = page == "features" ? Visibility.Visible : Visibility.Collapsed;
        SettingsTimeSection.Visibility = page == "time" ? Visibility.Visible : Visibility.Collapsed;
        SettingsControlsSection.Visibility = page == "controls" ? Visibility.Visible : Visibility.Collapsed;
        SettingsWorldSection.Visibility = page == "world" ? Visibility.Visible : Visibility.Collapsed;
        SettingsEffectsSection.Visibility = page == "effects" ? Visibility.Visible : Visibility.Collapsed;
        SettingsAttributionSection.Visibility = page == "attribution" ? Visibility.Visible : Visibility.Collapsed;
        BackMenuButton.Content = "Back";
        PaneTitle.Text = page switch
        {
            "graphics" => "Graphics",
            "features" => "Features",
            "time" => "Time",
            "controls" => "Controls",
            "world" => "World",
            "effects" => "Sound",
            "attribution" => "Credits",
            _ => "Settings"
        };
        SaveUserSettings();
    }

    private void RenderTestOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        SetGraphicsPresetCustom();
        _renderSkyEnabled = RenderSkyBox.IsChecked == true;
        _renderVoidEnabled = RenderVoidBox.IsChecked == true;
        _renderGridEnabled = RenderGridPassBox.IsChecked == true;
        bool wasChunkRenderingEnabled = _renderChunksEnabled;
        _renderChunksEnabled = RenderChunksBox.IsChecked == true;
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
        _smoothFarTexturesEnabled = SmoothFarTexturesBox.IsChecked == true;
        _microvoxelLodEnabled = MicrovoxelLodBox.IsChecked == true;
        _renderParticlesEnabled = RenderParticlesBox.IsChecked == true;
        bool editorOverlaysWereEnabled = _renderEditorOverlaysEnabled;
        _renderEditorOverlaysEnabled = RenderEditorOverlaysBox.IsChecked == true;
        if (_renderEditorOverlaysEnabled && !editorOverlaysWereEnabled)
            UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        _adaptiveMeshWorkersEnabled = AdaptiveMeshWorkersBox.IsChecked == true;
        if (!_adaptiveMeshWorkersEnabled)
            _cpuWorkerScheduler.SetFixedLimit(MaximumConcurrentChunkBuildJobs);
        _emergencyFallbackEnabled = EmergencyFallbackBox.IsChecked == true;
        if (!_emergencyFallbackEnabled)
            _emergencyQualityFallbackActive = false;
        UpdateResourceMonitorLifecycle();
        // These options affect mesh data only. Keep the current GPU meshes visible
        // until each replacement has been built and uploaded successfully.
        if (meshingChanged) RemeshBuiltChunks();
        if (wasChunkRenderingEnabled != _renderChunksEnabled)
        {
            if (_renderChunksEnabled)
            {
                _chunkBuildQueueDirty = true;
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

    private void RayProxyRendering_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        bool enabled = RayProxyRenderingBox.IsChecked == true;
        if (_rayProxyRenderingEnabled == enabled && (!enabled || _rayProxyDrawingEnabled)) return;
        _rayProxyRenderingEnabled = enabled;
        if (enabled && !_rayProxyDrawingEnabled)
        {
            _rayProxyDrawingEnabled = true;
            RayProxyDrawingBox.IsChecked = true;
        }
        VoxelOpenGlRenderer.SetRayChunkDrawingEnabled(_rayProxyDrawingEnabled);
        RemeshBuiltChunks();
        RequestViewportRender();
        SaveUserSettingsNow();
    }

    private void RayProxyDrawing_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        bool enabled = RayProxyDrawingBox.IsChecked == true;
        if (_rayProxyDrawingEnabled == enabled) return;
        _rayProxyDrawingEnabled = enabled;
        if (!enabled && _rayProxyRenderingEnabled)
        {
            _rayProxyRenderingEnabled = false;
            RayProxyRenderingBox.IsChecked = false;
            RemeshBuiltChunks();
        }
        VoxelOpenGlRenderer.SetRayChunkDrawingEnabled(enabled);
        RequestViewportRender();
        SaveUserSettingsNow();
    }

    private void StreamingRetention_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _streamingRetentionEnabled = StreamingRetentionBox.IsChecked == true;
        _chunkBuildQueueDirty = true;
        UpdateChunkVisibility(force: true);
        SaveUserSettingsNow();
    }

    private void CullingDiagnostics_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _caveCullingEnabled = CaveCullingBox.IsChecked == true;
        _frustumCullingEnabled = FrustumCullingBox.IsChecked == true;
        _renderDistanceCullingEnabled = RenderDistanceCullingBox.IsChecked == true;
        VoxelOpenGlRenderer.CaveCulling = _caveCullingEnabled;
        VoxelOpenGlRenderer.FrustumCulling = _frustumCullingEnabled;
        VoxelOpenGlRenderer.RenderDistanceCulling = _renderDistanceCullingEnabled;
        RequestViewportRender();
        SaveUserSettingsNow();
    }

    private void AdditionalRenderFeatures_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _rayBoundsAccelerationEnabled = RayBoundsAccelerationBox.IsChecked == true;
        _multiDrawSubmissionEnabled = MultiDrawSubmissionBox.IsChecked == true;
        _regionFrustumCullingEnabled = RegionFrustumCullingBox.IsChecked == true;
        _regionBatchingEnabled = RegionBatchingBox.IsChecked == true;
        _frontToBackRegionSortingEnabled = FrontToBackRegionSortingBox.IsChecked == true;
        VoxelOpenGlRenderer.SetRayBoundsAccelerationEnabled(_rayBoundsAccelerationEnabled);
        VoxelOpenGlRenderer.MultiDrawSubmissionEnabled = _multiDrawSubmissionEnabled;
        VoxelOpenGlRenderer.RegionFrustumCulling = _regionFrustumCullingEnabled;
        VoxelOpenGlRenderer.RegionBatchingEnabled = _regionBatchingEnabled;
        VoxelOpenGlRenderer.FrontToBackRegionSortingEnabled = _frontToBackRegionSortingEnabled;
        RequestViewportRender();
        SaveUserSettingsNow();
    }

    private void GraphicsPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded || GraphicsPresetBox.SelectedItem is not ComboBoxItem item) return;
        string preset = item.Tag?.ToString() ?? "";
        if (preset is not ("Auto" or "Low" or "Medium" or "High" or "Very High" or "Custom")) return;
        _graphicsPreset = preset;
        _graphicsPresetInitialized = true;
        if (preset == "Custom")
        {
            SaveUserSettings();
            return;
        }
        ApplyGraphicsPreset();
    }

    private void ApplyGraphicsPreset(bool saveSettings = true)
    {
        int renderDistanceChunks;
        double renderScale;
        int antiAliasing;
        bool ambientOcclusion;
        bool sunlightShading;
        bool atmosphericFade;
        bool particles;

        switch (_graphicsPreset)
        {
            case "Auto":
                renderDistanceChunks = _hardwareTuning.RenderDistanceChunks;
                renderScale = _hardwareTuning.StaticRenderScale;
                antiAliasing = _hardwareTuning.AntiAliasingSamples;
                ambientOcclusion = true;
                sunlightShading = true;
                atmosphericFade = false;
                particles = true;
                break;
            case "Low":
                renderDistanceChunks = 4;
                renderScale = 0.5;
                antiAliasing = 0;
                ambientOcclusion = false;
                sunlightShading = true;
                atmosphericFade = false;
                particles = false;
                break;
            case "High":
                renderDistanceChunks = 12;
                renderScale = 1.0;
                antiAliasing = 4;
                ambientOcclusion = true;
                sunlightShading = true;
                atmosphericFade = false;
                particles = true;
                break;
            case "Very High":
                renderDistanceChunks = 16;
                renderScale = 1.0;
                antiAliasing = 8;
                ambientOcclusion = true;
                sunlightShading = true;
                atmosphericFade = true;
                particles = true;
                break;
            default:
                _graphicsPreset = "Medium";
                renderDistanceChunks = 6;
                renderScale = 0.5;
                antiAliasing = 0;
                ambientOcclusion = false;
                sunlightShading = true;
                atmosphericFade = false;
                particles = false;
                break;
        }

        // These are baked into the chunk meshes and their light.
        bool remesh = (_greedyMeshingEnabled, _blockFaceCullingEnabled, _blockAmbientOcclusionEnabled,
            _blockSunlightShadingEnabled) != (true, true, ambientOcclusion, sunlightShading) &&
            _chunkMeshesKnown.Count > 0;
        _graphicsPresetInitialized = true;
        bool wasSuppressed = _suppressUiEvents;
        _suppressUiEvents = true;
        _renderDistanceBlocks = renderDistanceChunks * RenderChunkSize;
        _verticalRenderDistanceChunks = renderDistanceChunks;
        _renderResolutionScale = renderScale;
        _antiAliasingSamples = antiAliasing;
        _motionScalePercent = 0;
        _renderSkyEnabled = true;
        _renderVoidEnabled = true;
        _renderFloorEnabled = true;
        _renderChunksEnabled = true;
        _gridRegionCacheEnabled = true;
        _pixelCrispUpscalingEnabled = true;
        _greedyMeshingEnabled = true;
        _blockFaceCullingEnabled = true;
        _blockAmbientOcclusionEnabled = ambientOcclusion;
        _blockSunlightShadingEnabled = sunlightShading;
        _blockAtmosphericFadeEnabled = atmosphericFade;
        _nearestBlockTexturesEnabled = true;
        _smoothFarTexturesEnabled = false;
        _renderParticlesEnabled = particles;
        _renderEditorOverlaysEnabled = true;
        _adaptiveMeshWorkersEnabled = true;
        _emergencyFallbackEnabled = false;

        HorizontalRenderDistanceSlider.Value = renderDistanceChunks;
        HorizontalRenderDistanceValue.Text = $"{renderDistanceChunks} chunks";
        VerticalRenderDistanceSlider.Value = renderDistanceChunks;
        VerticalRenderDistanceValue.Text = $"{renderDistanceChunks} chunks";
        RenderResolutionScaleBox.SelectedItem = RenderResolutionScaleBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == _renderResolutionScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        MotionResolutionBox.SelectedItem = MotionResolutionBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == "0");
        PixelCrispUpscalingBox.IsChecked = _pixelCrispUpscalingEnabled;
        AntiAliasingBox.SelectedItem = AntiAliasingBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == _antiAliasingSamples.ToString());
        RenderSkyBox.IsChecked = _renderSkyEnabled;
        RenderVoidBox.IsChecked = _renderVoidEnabled;
        RenderChunksBox.IsChecked = _renderChunksEnabled;
        GreedyMeshingBox.IsChecked = _greedyMeshingEnabled;
        BlockFaceCullingBox.IsChecked = _blockFaceCullingEnabled;
        BlockAmbientOcclusionBox.IsChecked = _blockAmbientOcclusionEnabled;
        BlockSunlightShadingBox.IsChecked = _blockSunlightShadingEnabled;
        BlockAtmosphericFadeBox.IsChecked = _blockAtmosphericFadeEnabled;
        NearestBlockTexturesBox.IsChecked = _nearestBlockTexturesEnabled;
        SmoothFarTexturesBox.IsChecked = _smoothFarTexturesEnabled;
        RenderParticlesBox.IsChecked = _renderParticlesEnabled;
        RenderEditorOverlaysBox.IsChecked = _renderEditorOverlaysEnabled;
        AdaptiveMeshWorkersBox.IsChecked = _adaptiveMeshWorkersEnabled;
        EmergencyFallbackBox.IsChecked = _emergencyFallbackEnabled;
        _suppressUiEvents = wasSuppressed;
        if (remesh) RemeshBuiltChunks();

        RenderResolutionStatusText.Text = string.Empty;
        RenderResolutionStatusText.Visibility = Visibility.Collapsed;
        AntiAliasingStatusText.Text = string.Empty;
        AntiAliasingStatusText.Visibility = Visibility.Collapsed;

        if (_openGlAvailable && _editorStateInitialized && _renderChunksEnabled)
        {
            _chunkBuildQueueDirty = true;
            UpdateChunkVisibility(true);
            UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        }
        RequestViewportRender();
        if (saveSettings)
        {
            SaveUserSettings();
            ShowStatus($"{_graphicsPreset} graphics");
        }
    }

    private void SetGraphicsPresetCustom()
    {
        if (_suppressUiEvents || _graphicsPreset == "Custom") return;
        _graphicsPreset = "Custom";
        _graphicsPresetInitialized = true;
        GraphicsPresetBox.SelectedItem = GraphicsPresetBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == "Custom");
    }

    private void MemoryBudgetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        int selected = Math.Clamp((int)Math.Round(MemoryBudgetSlider.Value), 1, MemoryBudget.MaximumGigabytes);
        if (_memoryBudgetGb == selected) return;
        _memoryBudgetGb = selected;
        _streamingDistance.ResetWait();
        MemoryBudget.ConfigureMemoryLimit(selected);
        MemoryBudgetValue.Text = $"{selected} GB";
        SaveUserSettings();
        ShowStatus($"Memory {selected} GB");
    }

    private void UpdateResourceMonitorLifecycle()
    {
        if (_renderShutdown.IsCancellationRequested || Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished)
            return;

        if (_systemResourceMonitor is null)
        {
            _systemResourceMonitor = new SystemResourceMonitor(gpuEnabled: true);
            _systemResourceMonitor.Start();
        }
        if (!_resourceMetricsTimer.IsEnabled) _resourceMetricsTimer.Start();
    }

    private void GridSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _showEditorGrid = ShowEditorGridBox.IsChecked == true;
        if (GridSizeBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int size))
            _gridDetail = Math.Clamp(size, 0, 2);
        RequestViewportRender();
        SaveUserSettings();
    }

    private void GridPass_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _renderGridEnabled = RenderGridPassBox.IsChecked == true;
        RequestViewportRender();
        SaveUserSettings();
    }

    private void RenderResolutionScale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || RenderResolutionScaleBox.SelectedItem is not ComboBoxItem item) return;
        SetGraphicsPresetCustom();
        _renderResolutionScale = item.Tag?.ToString() switch
        {
            "1" => 1.0,
            "0.75" => 0.75,
            _ => 0.5
        };
        RequestViewportRender();
        SaveUserSettings();
    }

    // Not part of a graphics preset: changing these keeps the preset.
    private void GpuLimit_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _gpuLimitEnabled = GpuLimitBox.IsChecked == true;
        RequestViewportRender();
        SaveUserSettings();
    }

    private void GpuLimitSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _gpuLimitPercent = (int)e.NewValue;
        GpuLimitBox.Content = $"GPU limit {_gpuLimitPercent}%";
        RequestViewportRender();
        SaveUserSettings();
    }

    private void EdgeDots_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _edgeDotsEnabled = EdgeDotsBox.IsChecked == true;
        RequestViewportRender();
        SaveUserSettings();
    }

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded || ThemeBox.SelectedItem is not ComboBoxItem item) return;
        ApplyTheme(item.Tag as string);
        SaveUserSettings();
    }

    private void MotionResolution_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || MotionResolutionBox.SelectedItem is not ComboBoxItem item ||
            !int.TryParse(item.Tag?.ToString(), out int percent)) return;
        SetGraphicsPresetCustom();
        _motionScalePercent = percent;
        RequestViewportRender();
        SaveUserSettings();
    }

    /// <summary>Machine limits apply under every preset; Auto also takes its quality from them.</summary>
    private void ApplyHardwareTuning(string gpuName, long videoMemoryBytes, bool softwareRenderer)
    {
        _hardwareTuning = HardwareTuner.Tune(new HardwareInfo(gpuName, videoMemoryBytes,
            CpuHardware.LogicalProcessorCount, CpuHardware.TotalPhysicalMemoryBytes, softwareRenderer));
        MemoryBudget.ConfigureHardwareLimits(_hardwareTuning.MeshWorkers,
            _hardwareTuning.LoadsInFlight, _hardwareTuning.GpuLimitBytes);
        _cpuWorkerScheduler.SetFixedLimit(_hardwareTuning.MeshWorkers);
    }

    private void MoveSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _moveSpeed = MoveSpeedSlider.Value;
        MoveSpeedValue.Text = $"{_moveSpeed:0.0}×";
        SaveUserSettings();
    }

    private void MoveSpeedSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        AdjustMovementSpeedFromWheel(e.Delta);
        e.Handled = true;
    }

    private void AdjustMovementSpeedFromWheel(double delta)
    {
        if (!_editorStateInitialized || delta == 0) return;
        double previous = _moveSpeed;
        double next = PlayerMovementRules.AdjustMoveSpeedFromWheel(previous, delta);
        if (Math.Abs(next - previous) < 1e-9)
        {
            ShowStatus($"Speed {next:0.0}×");
            return;
        }
        MoveSpeedSlider.Value = next;
        _moveSpeed = next;
        MoveSpeedValue.Text = $"{_moveSpeed:0.0}×";
        SaveUserSettings();
        ShowStatus($"Speed {_moveSpeed:0.0}×");
    }
    private void SensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _mouseSensitivity = Math.Clamp(SensitivitySlider.Value, 0, 1);
        SensitivityValue.Text = $"{Math.Round(_mouseSensitivity * 200):0}%";
        SaveUserSettings();
    }

    private void FrameRateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        int index = Math.Clamp((int)Math.Round(FrameRateSlider.Value), 0, FrameRateOptions.Length - 1);
        _maxFrameRate = FrameRateOptions[index];
        FrameRateValue.Text = _maxFrameRate <= 0 ? "Uncapped" : $"{GetEffectiveFrameRateLimit()} FPS";
        UpdateFramePacingSettings();
        SaveUserSettings();
    }

    private void HorizontalRenderDistanceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        SetGraphicsPresetCustom();
        int chunks = Math.Clamp((int)Math.Round(HorizontalRenderDistanceSlider.Value), MinRenderDistanceChunks, MaxRenderDistanceChunks);
        _renderDistanceBlocks = chunks * RenderChunkSize;
        GpuViewCap.Reset();
        _chunkBuildQueueDirty = true;
        UpdateChunkVisibility(true);
        UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
        RequestViewportRender();
        SaveUserSettings();
    }

    private void VerticalRenderDistanceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        SetGraphicsPresetCustom();
        _verticalRenderDistanceChunks = Math.Clamp((int)Math.Round(VerticalRenderDistanceSlider.Value),
            MinRenderDistanceChunks, MaxRenderDistanceChunks);
        GpuViewCap.Reset();
        _chunkBuildQueueDirty = true;
        UpdateChunkVisibility(true);
        VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
        RequestViewportRender();
        SaveUserSettings();
    }

    private void AntiAliasing_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || AntiAliasingBox.SelectedItem is not ComboBoxItem item ||
            !int.TryParse(item.Tag?.ToString(), out int samples)) return;
        SetGraphicsPresetCustom();
        _antiAliasingSamples = samples;
        AntiAliasingStatusText.Text = string.Empty;
        AntiAliasingStatusText.Visibility = Visibility.Collapsed;
        RequestViewportRender();
        SaveUserSettings();
    }

    private static readonly int[] FrameRateOptions = [15, 24, 30, 50, 60, 120, 128, 0];

    private int GetEffectiveFrameRateLimit() =>
        _maxFrameRate <= 0 ? 1000 : Math.Clamp(_maxFrameRate, 1, 1000);

    private void UpdateFramePacingSettings()
    {
        Interlocked.Exchange(ref _lastRenderTimestamp, 0);
        Interlocked.Exchange(ref _lastFramePacingTimestamp, 0);
        Interlocked.Exchange(ref _framePacingElapsedTicks, 0);
        _renderHost.SetFrameRateLimit(_maxFrameRate);
        FrameRateValue.Text = _maxFrameRate <= 0 ? "Uncapped" : $"{GetEffectiveFrameRateLimit()} FPS";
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
        _savedSkyTime = Math.Clamp(SkyTimeSlider.Value / 24.0, 0.0, 0.999999);
        _renderBackend.SetSkyTime(_savedSkyTime.Value);
        SkyTimeUiTimer_Tick(this, EventArgs.Empty);
        RequestViewportRender();
        SaveUserSettings();
    }

    private void SkyTimePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !double.TryParse(button.Tag?.ToString(),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double phase)) return;
        _savedSkyTime = Math.Clamp(phase, 0.0, 0.999999);
        _renderBackend.SetSkyTime(_savedSkyTime.Value);
        SkyTimeUiTimer_Tick(this, EventArgs.Empty);
        RequestViewportRender();
        SaveUserSettings();
    }

    private void SkyTimeSpeed_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || SkyTimeSpeedBox.SelectedItem is not ComboBoxItem item ||
            !double.TryParse(item.Tag?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double speed)) return;
        _savedSkyTimeSpeed = speed;
        _renderBackend.SetSkyTimeSpeed(speed);
        RequestViewportRender();
        SaveUserSettings();
    }
}
