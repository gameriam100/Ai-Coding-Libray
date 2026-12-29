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
    private void SaveUserSettings()
    {
        if (_exitPersistenceDisabled || _settingsSavePending ||
            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _settingsSavePending = true;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _settingsSavePending = false;
                if (!_exitPersistenceDisabled)
                    SaveUserSettingsNow();
            }));
        }
        catch (InvalidOperationException)
        {
            _settingsSavePending = false;
        }
    }

    private bool _settingsSavePending;

    private void SaveUserSettingsNow()
    {
        _settingsSaveTimer.Stop();
        if (_exitPersistenceDisabled || !_editorStateInitialized) return;
        string temporaryPath = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            var data = new UserSettingsDto
            {
                ChunkCount = 1, SelectedBlockId = SelectedBlock.Id, BrushMode = _brushMode,
                EditorMode = _editorMode, SelectionModeEnabled = _editorMode == "Selection",
                DrawingPlane = _drawingPlane, BrushShape = _brushShape, BrushSize = _brushSize,
                MirrorX = _mirrorX, MirrorY = _mirrorY,
                ConnectedBlocks = BuildModeRules.IsConnectedBlocksMode(_editorMode),
                MoveSpeed = _moveSpeed, MouseSensitivity = _mouseSensitivity,
                FieldOfView = _fieldOfView, BlockRange = _blockRange, InfiniteRange = _infiniteRange,
                NoClip = _noClip, TwoDMode = _twoDMode, PlaceSounds = _placeSounds, BreakSounds = _breakSounds,
                Particles = _particlesEnabled, EffectsVolume = _effectsVolume, IsPinned = _isPinned,
                ActiveTab = _activeTab,
                ActiveSettingsPage = _activeSettingsPage,
                ActiveWorldId = _activeWorldId,
                MaxFrameRate = _maxFrameRate,
                AntiAliasingSamples = _antiAliasingSamples,
                RenderDistanceBlocks = _renderDistanceBlocks,
                VerticalRenderDistanceChunks = _verticalRenderDistanceChunks,
                RenderResolutionScale = _renderResolutionScale,
                MotionResolutionPercent = _motionScalePercent,
                Theme = _theme, GpuLimitEnabled = _gpuLimitEnabled, GpuLimitPercent = _gpuLimitPercent, EdgeDotsEnabled = _edgeDotsEnabled,
                UiSize = _uiSize, TouchHud = _touchHudMode, ShowFps = _showFps, ShowDiagnostics = _showDiagnosticsBox,
                RenderScaleMigrationVersion = 1,
                VisualQualityMigrationVersion = HardwareTuner.SettingsVersion,
                SkylightLightingVersion = 1,
                ShowEditorGrid = _showEditorGrid,
                GridDetail = _gridDetail,
                RenderSkyEnabled = _renderSkyEnabled,
                RenderVoidEnabled = _renderVoidEnabled,
                RenderFloorEnabled = _renderFloorEnabled,
                RenderGridEnabled = _renderGridEnabled,
                RenderChunksEnabled = _renderChunksEnabled,
                GridRegionCacheEnabled = _gridRegionCacheEnabled,
                PixelCrispUpscalingEnabled = _pixelCrispUpscalingEnabled,
                GreedyMeshingEnabled = _greedyMeshingEnabled,
                BlockFaceCullingEnabled = _blockFaceCullingEnabled,
                BlockAmbientOcclusionEnabled = _blockAmbientOcclusionEnabled,
                BlockSunlightShadingEnabled = _blockSunlightShadingEnabled,
                BlockAtmosphericFadeEnabled = _blockAtmosphericFadeEnabled,
                NearestBlockTexturesEnabled = _nearestBlockTexturesEnabled,
                SmoothFarTexturesEnabled = _smoothFarTexturesEnabled,
                MicrovoxelLodEnabled = _microvoxelLodEnabled,
                RenderParticlesEnabled = _renderParticlesEnabled,
                RenderEditorOverlaysEnabled = _renderEditorOverlaysEnabled,
                AdaptiveMeshWorkersEnabled = _adaptiveMeshWorkersEnabled,
                EmergencyFallbackEnabled = _emergencyFallbackEnabled,
                RayProxyRenderingEnabled = _rayProxyRenderingEnabled,
                RayProxyDrawingEnabled = _rayProxyDrawingEnabled,
                CaveCullingEnabled = _caveCullingEnabled,
                FrustumCullingEnabled = _frustumCullingEnabled,
                RenderDistanceCullingEnabled = _renderDistanceCullingEnabled,
                RayBoundsAccelerationEnabled = _rayBoundsAccelerationEnabled,
                MultiDrawSubmissionEnabled = _multiDrawSubmissionEnabled,
                RegionFrustumCullingEnabled = _regionFrustumCullingEnabled,
                RegionBatchingEnabled = _regionBatchingEnabled,
                FrontToBackRegionSortingEnabled = _frontToBackRegionSortingEnabled,
                StreamingRetentionEnabled = _streamingRetentionEnabled,
                GraphicsPreset = _graphicsPreset,
                MemoryBudgetGb = _memoryBudgetGb,
                SkyTime = _renderBackend.GetSkyTime() ?? _savedSkyTime,
                SkyTimeSpeed = _renderBackend.GetSkyTimeSpeed() ?? _savedSkyTimeSpeed,
                MouseSensitivityScaleVersion = 1
            };
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(data, JsonOptions));
            File.Move(temporaryPath, SettingsPath, overwrite: true);
        }
        catch (Exception exception)
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
            LogUserSettingsFailure("save", exception);
        }
    }

    private void LogUserSettingsFailure(string operation, Exception exception)
    {
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.AppendAllText(Path.Combine(AppDataFolder, "settings-error.log"),
                $"[{DateTimeOffset.Now:O}] Settings {operation} failed: {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
    }

    private bool _presetMigrated;

    private void LoadUserSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var data = JsonSerializer.Deserialize<UserSettingsDto>(File.ReadAllText(SettingsPath), JsonOptions);
            if (data is null) return;
            bool applyVisualDefaults = data.VisualQualityMigrationVersion < 1;
            bool restoreWorldRenderDefaults = data.VisualQualityMigrationVersion < 3;
            bool restorePreviewOverlayDefaults = data.VisualQualityMigrationVersion < 4;
            bool applyBalancedDefaults = data.VisualQualityMigrationVersion < 2 && data.GraphicsPreset == "Medium";
            // Settings are read again after the world list has picked a valid world. An id
            // from an older file (missing, or a deleted world) must not replace it: every
            // later save would fail.
            if (!_editorInitializationStarted) _activeWorldId = data.ActiveWorldId ?? "";
            _activeTab = data.ActiveTab is "menu" or "modes" or "blocks" or "maker" or
                "waypoints" or "attributes" or "settings" or "worlds" or "export" or "keybinds"
                ? data.ActiveTab : "menu";
            _activeSettingsPage = data.ActiveSettingsPage is "menu" or "graphics" or "features" or "time" or
                "controls" or "world" or "effects" or "attribution"
                ? data.ActiveSettingsPage : "menu";
            _drawingPlane = data.DrawingPlane; _brushShape = data.BrushShape;
            _editorMode = BuildModeRules.RestoreEditorMode(
                data.EditorMode, data.BrushMode, data.SelectionModeEnabled,
                legacyConnectedBlocksEnabled: data.ConnectedBlocks);
            _brushMode = BuildModeRules.GetBrushMode(_editorMode);
            _selectionModeEnabled = BuildModeRules.IsSelectionMode(_editorMode);
            _connectedBlocks = BuildModeRules.IsConnectedBlocksMode(_editorMode);
            _brushSize = Math.Clamp(data.BrushSize, 1, 16);
            _mirrorX = data.MirrorX; _mirrorY = data.MirrorY;
            _moveSpeed = Math.Clamp(data.MoveSpeed, 1, 10);
            _mouseSensitivity = data.MouseSensitivityScaleVersion >= 1
                ? Math.Clamp(data.MouseSensitivity, 0, 1)
                : Math.Clamp(data.MouseSensitivity / 2.0, 0, 1);
            _fieldOfView = Math.Clamp(data.FieldOfView, 50, 110); _blockRange = Math.Clamp(data.BlockRange, 1, 64);
            _infiniteRange = data.InfiniteRange; _noClip = data.NoClip; _twoDMode = data.TwoDMode; _smallBlocksMode = false;
            _placeSounds = data.PlaceSounds; _breakSounds = data.BreakSounds; _particlesEnabled = data.Particles;
            _effectsVolume = Math.Clamp(data.EffectsVolume, 0, 1); _isPinned = data.IsPinned;
            _maxFrameRate = FrameRateOptions.Contains(data.MaxFrameRate) ? data.MaxFrameRate : 60;
            _antiAliasingSamples = new[] { 0, 2, 4, 8 }.Contains(data.AntiAliasingSamples) ? data.AntiAliasingSamples : 0;
            _renderDistanceBlocks = Math.Clamp(
                (int)Math.Round(data.RenderDistanceBlocks / RenderChunkSize),
                MinRenderDistanceChunks, MaxRenderDistanceChunks) * RenderChunkSize;
            _verticalRenderDistanceChunks = Math.Clamp(
                data.VerticalRenderDistanceChunks, MinRenderDistanceChunks, MaxRenderDistanceChunks);
            _renderResolutionScale = data.RenderScaleMigrationVersion < 1
                ? 1.0
                : data.RenderResolutionScale >= 0.875 ? 1.0
                : data.RenderResolutionScale >= 0.625 ? 0.75 : 0.5;
            _motionScalePercent = data.MotionResolutionPercent is 100 or 75 or 50 or 35
                ? data.MotionResolutionPercent : 0;
            _showEditorGrid = data.ShowEditorGrid;
            _uiSize = ShellRules.NormalizeUiSize(data.UiSize);
            _theme = ThemePalette.Normalize(data.Theme);
            _gpuLimitEnabled = data.GpuLimitEnabled;
            _gpuLimitPercent = Math.Clamp(data.GpuLimitPercent, 10, 60);
            _edgeDotsEnabled = data.EdgeDotsEnabled;
            _touchHudMode = data.TouchHud is "On" or "Off" ? data.TouchHud : "Auto";
            _showFps = data.ShowFps;
            _showDiagnosticsBox = data.ShowDiagnostics;
            _renderSkyEnabled = applyVisualDefaults || data.RenderSkyEnabled;
            _renderVoidEnabled = restoreWorldRenderDefaults || data.RenderVoidEnabled;
            _renderFloorEnabled = true;
            _renderGridEnabled = restoreWorldRenderDefaults || data.RenderGridEnabled;
            _renderChunksEnabled = restoreWorldRenderDefaults || data.RenderChunksEnabled;
            _gridRegionCacheEnabled = true;
            _pixelCrispUpscalingEnabled = data.PixelCrispUpscalingEnabled;
            _greedyMeshingEnabled = data.GreedyMeshingEnabled;
            _blockFaceCullingEnabled = data.BlockFaceCullingEnabled;
            _blockAmbientOcclusionEnabled = data.BlockAmbientOcclusionEnabled;
            _blockSunlightShadingEnabled = applyVisualDefaults || data.SkylightLightingVersion < 1 || data.BlockSunlightShadingEnabled;
            _blockAtmosphericFadeEnabled = applyVisualDefaults ? false : data.BlockAtmosphericFadeEnabled;
            _nearestBlockTexturesEnabled = data.NearestBlockTexturesEnabled;
            _smoothFarTexturesEnabled = data.SmoothFarTexturesEnabled;
            _microvoxelLodEnabled = data.MicrovoxelLodEnabled;
            _renderParticlesEnabled = data.RenderParticlesEnabled;
            _renderEditorOverlaysEnabled = restorePreviewOverlayDefaults || data.RenderEditorOverlaysEnabled;
            _adaptiveMeshWorkersEnabled = data.AdaptiveMeshWorkersEnabled;
            _emergencyFallbackEnabled = data.EmergencyFallbackEnabled;
            _rayProxyRenderingEnabled = data.RayProxyRenderingEnabled;
            // Old settings could leave proxy generation enabled with its draw pass disabled.
            // Keep existing worlds drawable by normalizing that incompatible combination.
            _rayProxyDrawingEnabled = data.RayProxyDrawingEnabled || data.RayProxyRenderingEnabled;
            _caveCullingEnabled = data.CaveCullingEnabled;
            _frustumCullingEnabled = data.FrustumCullingEnabled;
            _renderDistanceCullingEnabled = data.RenderDistanceCullingEnabled;
            _rayBoundsAccelerationEnabled = data.RayBoundsAccelerationEnabled;
            _multiDrawSubmissionEnabled = data.MultiDrawSubmissionEnabled;
            _regionFrustumCullingEnabled = data.RegionFrustumCullingEnabled;
            _regionBatchingEnabled = data.RegionBatchingEnabled;
            _frontToBackRegionSortingEnabled = data.FrontToBackRegionSortingEnabled;
            _streamingRetentionEnabled = data.StreamingRetentionEnabled;
            VoxelOpenGlRenderer.CaveCulling = _caveCullingEnabled;
            VoxelOpenGlRenderer.FrustumCulling = _frustumCullingEnabled;
            VoxelOpenGlRenderer.RenderDistanceCulling = _renderDistanceCullingEnabled;
            VoxelOpenGlRenderer.SetRayBoundsAccelerationEnabled(_rayBoundsAccelerationEnabled);
            VoxelOpenGlRenderer.SetRayChunkDrawingEnabled(_rayProxyDrawingEnabled);
            VoxelOpenGlRenderer.MultiDrawSubmissionEnabled = _multiDrawSubmissionEnabled;
            VoxelOpenGlRenderer.RegionFrustumCulling = _regionFrustumCullingEnabled;
            VoxelOpenGlRenderer.RegionBatchingEnabled = _regionBatchingEnabled;
            VoxelOpenGlRenderer.FrontToBackRegionSortingEnabled = _frontToBackRegionSortingEnabled;
            _memoryBudgetGb = Math.Clamp(data.MemoryBudgetGb, 1,
                MemoryBudget.MaximumGigabytesFor(CpuHardware.TotalPhysicalMemoryBytes));
            _graphicsPreset = data.GraphicsPreset is "Auto" or "Low" or "Medium" or "High" or "Very High" or "Custom"
                ? data.GraphicsPreset
                : "Custom";
            _graphicsPresetInitialized = true;
            string migrated = HardwareTuner.MigratePreset(_graphicsPreset, data.VisualQualityMigrationVersion);
            _presetMigrated |= migrated != _graphicsPreset;
            _graphicsPreset = migrated;
            if (applyBalancedDefaults)
            {
                _renderDistanceBlocks = 6 * RenderChunkSize;
                _verticalRenderDistanceChunks = 6;
                _renderResolutionScale = 0.5;
                _antiAliasingSamples = 0;
                _renderParticlesEnabled = false;
            }
            _gridDetail = Math.Clamp(data.GridDetail, 0, 2);
            if (data.SkyTime is double savedSkyTime && double.IsFinite(savedSkyTime) && savedSkyTime >= 0 && savedSkyTime < 1)
            {
                _savedSkyTime = savedSkyTime;
                _renderBackend.SetSkyTime(savedSkyTime);
            }
            if (data.SkyTimeSpeed is double savedSkySpeed &&
                (savedSkySpeed == 0 || savedSkySpeed == 1 || savedSkySpeed == 5 || savedSkySpeed == 20))
            {
                _savedSkyTimeSpeed = savedSkySpeed;
                _renderBackend.SetSkyTimeSpeed(savedSkySpeed);
            }
            if (_blocks.Any(b => b.Id == data.SelectedBlockId)) SelectedBlock = VisibleBlock(FindBlock(data.SelectedBlockId));
            if (data.VisualQualityMigrationVersion < HardwareTuner.SettingsVersion) SaveUserSettings();
        }
        catch (Exception exception)
        {
            LogUserSettingsFailure("load", exception);
        }
    }

    private void SyncUiFromState()
    {
        _suppressUiEvents = true;
        SyncEditorModeControls(updateEditorMode: true);
        DrawingPlaneBox.SelectedIndex = _drawingPlane == "Wall" ? 1 : 0;
        BrushShapeBox.SelectedItem = BrushShapeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Content?.ToString() == _brushShape);
        BrushSizeSlider.Value = _brushSize;
        MirrorXBox.IsChecked = _mirrorX; MirrorYBox.IsChecked = _mirrorY;
        MoveSpeedSlider.Value = _moveSpeed;
        MoveSpeedValue.Text = $"{_moveSpeed:0.0}×";
        SensitivitySlider.Value = _mouseSensitivity; FovSlider.Value = _fieldOfView;
        int fpsIndex = Array.IndexOf(FrameRateOptions, _maxFrameRate);
        FrameRateSlider.Value = fpsIndex >= 0 ? fpsIndex : 3;
        HorizontalRenderDistanceSlider.Value = HorizontalRenderDistanceChunks;
        HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
        VerticalRenderDistanceSlider.Value = VerticalRenderDistanceChunks;
        VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
        ShowEditorGridBox.IsChecked = _showEditorGrid;
        RenderSkyBox.IsChecked = _renderSkyEnabled;
        RenderVoidBox.IsChecked = _renderVoidEnabled;
        RenderGridPassBox.IsChecked = _renderGridEnabled;
        RenderChunksBox.IsChecked = _renderChunksEnabled;
        PixelCrispUpscalingBox.IsChecked = _pixelCrispUpscalingEnabled;
        GreedyMeshingBox.IsChecked = _greedyMeshingEnabled;
        BlockFaceCullingBox.IsChecked = _blockFaceCullingEnabled;
        BlockAmbientOcclusionBox.IsChecked = _blockAmbientOcclusionEnabled;
        BlockSunlightShadingBox.IsChecked = _blockSunlightShadingEnabled;
        BlockAtmosphericFadeBox.IsChecked = _blockAtmosphericFadeEnabled;
        NearestBlockTexturesBox.IsChecked = _nearestBlockTexturesEnabled;
        SmoothFarTexturesBox.IsChecked = _smoothFarTexturesEnabled;
        MicrovoxelLodBox.IsChecked = _microvoxelLodEnabled;
        RenderParticlesBox.IsChecked = _renderParticlesEnabled;
        RenderEditorOverlaysBox.IsChecked = _renderEditorOverlaysEnabled;
        AdaptiveMeshWorkersBox.IsChecked = _adaptiveMeshWorkersEnabled;
        EmergencyFallbackBox.IsChecked = _emergencyFallbackEnabled;
        RayProxyRenderingBox.IsChecked = _rayProxyRenderingEnabled;
        RayProxyDrawingBox.IsChecked = _rayProxyDrawingEnabled;
        CaveCullingBox.IsChecked = _caveCullingEnabled;
        FrustumCullingBox.IsChecked = _frustumCullingEnabled;
        RenderDistanceCullingBox.IsChecked = _renderDistanceCullingEnabled;
        RayBoundsAccelerationBox.IsChecked = _rayBoundsAccelerationEnabled;
        MultiDrawSubmissionBox.IsChecked = _multiDrawSubmissionEnabled;
        RegionFrustumCullingBox.IsChecked = _regionFrustumCullingEnabled;
        RegionBatchingBox.IsChecked = _regionBatchingEnabled;
        FrontToBackRegionSortingBox.IsChecked = _frontToBackRegionSortingEnabled;
        StreamingRetentionBox.IsChecked = _streamingRetentionEnabled;
        MemoryBudgetSlider.Maximum = MemoryBudget.MaximumGigabytesFor(CpuHardware.TotalPhysicalMemoryBytes);
        MemoryBudgetSlider.Value = _memoryBudgetGb;
        MemoryBudgetValue.Text = $"{_memoryBudgetGb} GB";
        SkyTimeSpeedBox.SelectedItem = SkyTimeSpeedBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == _savedSkyTimeSpeed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        GraphicsPresetBox.SelectedItem = GraphicsPresetBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == _graphicsPreset);
        UiSizeBox.SelectedItem = UiSizeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _uiSize);
        TouchHudBox.SelectedItem = TouchHudBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _touchHudMode);
        ThemeBox.SelectedItem = ThemeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _theme);
        GpuLimitBox.IsChecked = _gpuLimitEnabled;
        GpuLimitSlider.Value = _gpuLimitPercent;
        GpuLimitBox.Content = $"GPU limit {_gpuLimitPercent}%";
        EdgeDotsBox.IsChecked = _edgeDotsEnabled;
        ShowFpsBox.IsChecked = _showFps;
        ShowDiagnosticsBox.IsChecked = _showDiagnosticsBox;
        GridSizeBox.SelectedItem = GridSizeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _gridDetail.ToString());
        RenderResolutionScaleBox.SelectedItem = RenderResolutionScaleBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _renderResolutionScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        MotionResolutionBox.SelectedItem = MotionResolutionBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _motionScalePercent.ToString());
        RenderResolutionStatusText.Text = string.Empty;
        RenderResolutionStatusText.Visibility = Visibility.Collapsed;
        AntiAliasingBox.SelectedItem = AntiAliasingBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _antiAliasingSamples.ToString());
        BlockRangeSlider.Value = _blockRange; InfiniteRangeBox.IsChecked = _infiniteRange;
        NoClipBox.IsChecked = _noClip; TwoDModeBox.IsChecked = _twoDMode;
        PlaceSoundsBox.IsChecked = _placeSounds; BreakSoundsBox.IsChecked = _breakSounds; ParticlesBox.IsChecked = _particlesEnabled;
        EffectsVolumeSlider.Value = _effectsVolume * 100;
        _positionalAudio?.SetMasterVolume((float)_effectsVolume);
        SelectionVisibleBox.IsChecked = _selectionVisible;
        _suppressUiEvents = false;
        ApplyTheme(_theme);
        ApplyUiScale();
        ApplyHudOptions();
        SelectedBlockLabel.Text = SelectedBlock.Name;
        ShowPixels(SelectedBlockPreview, DisplayTexture(SelectedBlock));
        UpdateBrushSizeLabel();
        MoveSpeedValue.Text = $"{_moveSpeed:0.0}×"; SensitivityValue.Text = $"{Math.Round(_mouseSensitivity * 200):0}%";
        FrameRateValue.Text = _maxFrameRate <= 0 ? "Uncapped" : $"{GetEffectiveFrameRateLimit()} FPS";
        HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
        VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
        AntiAliasingStatusText.Text = string.Empty;
        AntiAliasingStatusText.Visibility = Visibility.Collapsed;
        FovValue.Text = $"{_fieldOfView:0}°"; BlockRangeValue.Text = $"{_blockRange:0} blocks";
        EffectsVolumeValue.Text = $"{Math.Round(_effectsVolume * 100):0}%";
        BlockRangeSlider.IsEnabled = !_infiniteRange;
        bool drawingMode = _brushMode == "Drawing";
        DrawingOptionsPanel.Visibility = drawingMode ? Visibility.Visible : Visibility.Collapsed;
    }

}
