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
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private void SaveUserSettingsNow()
    {
        _settingsSaveTimer.Stop();
        string temporaryPath = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            var data = new UserSettingsDto
            {
                ChunkCount = 1, SelectedBlockId = SelectedBlock.Id, BrushMode = _brushMode,
                DrawingPlane = _drawingPlane, BrushShape = _brushShape, BrushSize = _brushSize,
                BuildSpeed = _buildSpeed, PlaceSpeed = _placeSpeed, MirrorX = _mirrorX, MirrorY = _mirrorY,
                ConnectedBlocks = _connectedBlocks,
                MoveSpeed = _moveSpeed, MouseSensitivity = _mouseSensitivity,
                FieldOfView = _fieldOfView, BlockRange = _blockRange, InfiniteRange = _infiniteRange,
                NoClip = _noClip, TwoDMode = _twoDMode, PlaceSounds = _placeSounds, BreakSounds = _breakSounds,
                Particles = _particlesEnabled, EffectsVolume = _effectsVolume, IsPinned = _isPinned,
                ActiveTab = _activeTab,
                MaxFrameRate = _maxFrameRate,
                AntiAliasingSamples = _antiAliasingSamples,
                RenderDistanceBlocks = _renderDistanceBlocks,
                VerticalRenderDistanceChunks = _verticalRenderDistanceChunks,
                RenderResolutionScale = _renderResolutionScale,
                RenderScaleMigrationVersion = 1,
                VisualQualityMigrationVersion = 1,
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
                RenderParticlesEnabled = _renderParticlesEnabled,
                RenderEditorOverlaysEnabled = _renderEditorOverlaysEnabled,
                AdaptiveMeshWorkersEnabled = _adaptiveMeshWorkersEnabled,
                EmergencyFallbackEnabled = _emergencyFallbackEnabled,
                GraphicsPreset = _graphicsPreset,
                MemoryBudgetGb = _memoryBudgetGb,
                MouseSensitivityScaleVersion = 1
            };
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(data, JsonOptions));
            File.Move(temporaryPath, SettingsPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        }
    }

    private void LoadUserSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var data = JsonSerializer.Deserialize<UserSettingsDto>(File.ReadAllText(SettingsPath), JsonOptions);
            if (data is null) return;
            bool applyVisualDefaults = data.VisualQualityMigrationVersion < 1;
            _brushMode = data.BrushMode; _drawingPlane = data.DrawingPlane; _brushShape = data.BrushShape;
            _brushSize = Math.Clamp(data.BrushSize, 1, 16); _buildSpeed = data.BuildSpeed; _placeSpeed = data.PlaceSpeed;
            _mirrorX = data.MirrorX; _mirrorY = data.MirrorY; _connectedBlocks = data.ConnectedBlocks;
            _moveSpeed = Math.Clamp(data.MoveSpeed, 1, 10);
            _mouseSensitivity = data.MouseSensitivityScaleVersion >= 1
                ? Math.Clamp(data.MouseSensitivity, 0, 1)
                : Math.Clamp(data.MouseSensitivity / 2.0, 0, 1);
            _fieldOfView = Math.Clamp(data.FieldOfView, 50, 110); _blockRange = Math.Clamp(data.BlockRange, 1, 64);
            _infiniteRange = data.InfiniteRange; _noClip = data.NoClip; _twoDMode = data.TwoDMode; _smallBlocksMode = false;
            _placeSounds = data.PlaceSounds; _breakSounds = data.BreakSounds; _particlesEnabled = data.Particles;
            _effectsVolume = Math.Clamp(data.EffectsVolume, 0, 1); _isPinned = data.IsPinned;
            _maxFrameRate = data.MaxFrameRate is 120 or 128
                ? 0
                : FrameRateOptions.Contains(data.MaxFrameRate) ? data.MaxFrameRate : 60;
            _antiAliasingSamples = new[] { 0, 2, 4, 8 }.Contains(data.AntiAliasingSamples) ? data.AntiAliasingSamples : 0;
            _renderDistanceBlocks = Math.Clamp(
                (int)Math.Round(data.RenderDistanceBlocks / RenderChunkSize),
                MinRenderDistanceChunks, MaxRenderDistanceChunks) * RenderChunkSize;
            _verticalRenderDistanceChunks = Math.Clamp(
                data.VerticalRenderDistanceChunks, MinRenderDistanceChunks, MaxRenderDistanceChunks);
            _renderResolutionScale = data.RenderScaleMigrationVersion < 1
                ? 1.0
                : data.RenderResolutionScale >= 0.875 ? 1.0 : 0.5;
            _showEditorGrid = data.ShowEditorGrid;
            _renderSkyEnabled = applyVisualDefaults || data.RenderSkyEnabled;
            _renderVoidEnabled = data.RenderVoidEnabled;
            _renderFloorEnabled = data.RenderFloorEnabled;
            _renderGridEnabled = data.RenderGridEnabled;
            _renderChunksEnabled = data.RenderChunksEnabled;
            _gridRegionCacheEnabled = true;
            _pixelCrispUpscalingEnabled = data.PixelCrispUpscalingEnabled;
            _greedyMeshingEnabled = data.GreedyMeshingEnabled;
            _blockFaceCullingEnabled = data.BlockFaceCullingEnabled;
            _blockAmbientOcclusionEnabled = data.BlockAmbientOcclusionEnabled;
            _blockSunlightShadingEnabled = applyVisualDefaults ? false : data.BlockSunlightShadingEnabled;
            _blockAtmosphericFadeEnabled = applyVisualDefaults ? false : data.BlockAtmosphericFadeEnabled;
            _nearestBlockTexturesEnabled = data.NearestBlockTexturesEnabled;
            _renderParticlesEnabled = data.RenderParticlesEnabled;
            _renderEditorOverlaysEnabled = data.RenderEditorOverlaysEnabled;
            _adaptiveMeshWorkersEnabled = data.AdaptiveMeshWorkersEnabled;
            _emergencyFallbackEnabled = data.EmergencyFallbackEnabled;
            _memoryBudgetGb = Math.Clamp(data.MemoryBudgetGb, 1, 2);
            _graphicsPreset = data.GraphicsPreset is "Low" or "Medium" or "High" or "Very High" or "Custom"
                ? data.GraphicsPreset
                : "Custom";
            _graphicsPresetInitialized = true;
            _gridDetail = Math.Clamp(data.GridDetail, 0, 2);
            if (_blocks.Any(b => b.Id == data.SelectedBlockId)) SelectedBlock = FindBlock(data.SelectedBlockId);
            if (applyVisualDefaults) SaveUserSettings();
        }
        catch { }
    }

    private void SyncUiFromState()
    {
        _suppressUiEvents = true;
        BrushModeBox.SelectedIndex = _brushMode switch { "Drawing" => 1, "Paint" => 2, _ => 0 };
        DrawingPlaneBox.SelectedIndex = _drawingPlane == "Wall" ? 1 : 0;
        BrushShapeBox.SelectedItem = BrushShapeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Content?.ToString() == _brushShape);
        BrushSizeSlider.Value = _brushSize;
        ConnectedBlocksBox.IsChecked = _connectedBlocks;
        MirrorXBox.IsChecked = _mirrorX; MirrorYBox.IsChecked = _mirrorY;
        MoveSpeedSlider.Value = _moveSpeed; SensitivitySlider.Value = _mouseSensitivity; FovSlider.Value = _fieldOfView;
        int fpsIndex = Array.IndexOf(FrameRateOptions, _maxFrameRate);
        FrameRateSlider.Value = fpsIndex >= 0 ? fpsIndex : 3;
        HorizontalRenderDistanceSlider.Value = HorizontalRenderDistanceChunks;
        HorizontalRenderDistanceValue.Text = $"{HorizontalRenderDistanceChunks} chunks";
        VerticalRenderDistanceSlider.Value = VerticalRenderDistanceChunks;
        VerticalRenderDistanceValue.Text = $"{VerticalRenderDistanceChunks} chunks";
        ShowEditorGridBox.IsChecked = _showEditorGrid;
        RenderSkyBox.IsChecked = _renderSkyEnabled;
        RenderVoidBox.IsChecked = _renderVoidEnabled;
        RenderFloorBox.IsChecked = _renderFloorEnabled;
        RenderGridPassBox.IsChecked = _renderGridEnabled;
        RenderChunksBox.IsChecked = _renderChunksEnabled;
        PixelCrispUpscalingBox.IsChecked = _pixelCrispUpscalingEnabled;
        GreedyMeshingBox.IsChecked = _greedyMeshingEnabled;
        BlockFaceCullingBox.IsChecked = _blockFaceCullingEnabled;
        BlockAmbientOcclusionBox.IsChecked = _blockAmbientOcclusionEnabled;
        BlockSunlightShadingBox.IsChecked = _blockSunlightShadingEnabled;
        BlockAtmosphericFadeBox.IsChecked = _blockAtmosphericFadeEnabled;
        NearestBlockTexturesBox.IsChecked = _nearestBlockTexturesEnabled;
        RenderParticlesBox.IsChecked = _renderParticlesEnabled;
        RenderEditorOverlaysBox.IsChecked = _renderEditorOverlaysEnabled;
        AdaptiveMeshWorkersBox.IsChecked = _adaptiveMeshWorkersEnabled;
        EmergencyFallbackBox.IsChecked = _emergencyFallbackEnabled;
        MemoryBudgetSlider.Value = _memoryBudgetGb;
        MemoryBudgetValue.Text = $"{_memoryBudgetGb} GB";
        GraphicsPresetBox.SelectedItem = GraphicsPresetBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == _graphicsPreset);
        DiagnosticsHudBorder.Visibility = Visibility.Visible;
        GridSizeBox.SelectedItem = GridSizeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _gridDetail.ToString());
        RenderResolutionScaleBox.SelectedItem = RenderResolutionScaleBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _renderResolutionScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        RenderResolutionStatusText.Text = string.Empty;
        RenderResolutionStatusText.Visibility = Visibility.Collapsed;
        AntiAliasingBox.SelectedItem = AntiAliasingBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Tag?.ToString() == _antiAliasingSamples.ToString());
        BlockRangeSlider.Value = _blockRange; InfiniteRangeBox.IsChecked = _infiniteRange;
        NoClipBox.IsChecked = _noClip; TwoDModeBox.IsChecked = _twoDMode;
        PlaceSoundsBox.IsChecked = _placeSounds; BreakSoundsBox.IsChecked = _breakSounds; ParticlesBox.IsChecked = _particlesEnabled;
        EffectsVolumeSlider.Value = _effectsVolume * 100;
        _positionalAudio?.SetMasterVolume((float)_effectsVolume);
        SelectionVisibleBox.IsChecked = _selectionVisible;
        PinButton.Content = _isPinned ? "📌" : "📍";
        PinButton.ToolTip = _isPinned
            ? "Pinned: viewport clicks keep this menu open"
            : "Unpinned: viewport clicks enter first-person mode";
        _suppressUiEvents = false;
        SelectedBlockLabel.Text = SelectedBlock.Name;
        SelectedBlockPreview.Background = PixelPreviewBrush(SelectedBlock.Texture!);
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
        PlaceSpeedLabel.Visibility = drawingMode ? Visibility.Collapsed : Visibility.Visible;
        PlaceSpeedPanel.Visibility = drawingMode ? Visibility.Collapsed : Visibility.Visible;
        UpdateSpeedButtonStyles();
    }

    private Task<ProjectDto?> ReadAutosaveAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                if (!File.Exists(AutosavePath)) return null;
                var dto = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(AutosavePath), JsonOptions);
                if (dto is null) return null;
                dto.Blocks ??= [];
                if (dto.Blocks.Count == 0 && dto.ChunkCount == 0) return null;
                return dto;
            }
            catch { return null; }
        });
    }

    private bool IsPlayerRecentlyActive()
    {
        if (!_isInteractive || _interactiveMenuOpen) return false;
        if (_leftDragging || _rightDragging || _pendingRawMouse.Magnitude > 0.05)
            return true;
        long lastInput = Interlocked.Read(ref _lastInteractiveInputTimestamp);
        if (lastInput <= 0) return false;
        double idleSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - lastInput) /
            (double)System.Diagnostics.Stopwatch.Frequency;
        // A mouse-look packet may already have been consumed by the render loop,
        // so retain a short quiet window before taking the world snapshot.
        return idleSeconds < 3.0;
    }

    private async void AutosaveTimer_Tick(object? sender, EventArgs e)
    {
        if (_loadingProject || !_autosaveDirty || _autosaveInProgress) return;
        // Do not compete with active play, edits, or chunk builds.
        if (_isInteractive || Volatile.Read(ref _activeChunkBuildJobs) > 0) return;
        if (IsPlayerRecentlyActive() || _editTimer.IsEnabled ||
            _placeQueue.Count > 0 || _breakQueue.Count > 0 || _pendingRenderCells.Count > 0) return;
        if ((DateTime.UtcNow - _lastChangeTime).TotalSeconds < 12.0) return;

        _autosaveInProgress = true;
        string? temporaryPath = null;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            int snapshotRevision = _autosaveRevision;
            if (!CanContinueAutosave(snapshotRevision)) return;

            // Copy block records in small UI-dispatcher slices. This avoids one long
            // Dictionary-to-List pass freezing camera input, placement, and WPF.
            var blockSnapshot = await CreateAutosaveBlockSnapshotAsync(snapshotRevision);
            if (blockSnapshot is null || !CanContinueAutosave(snapshotRevision)) return;

            var snapshot = CreateProjectDto(blockSnapshot);
            string json = await Task.Run(() => JsonSerializer.Serialize(snapshot, JsonOptions));
            if (!CanContinueAutosave(snapshotRevision)) return;

            temporaryPath = AutosavePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string writePath = temporaryPath;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(AppDataFolder);
                File.WriteAllText(writePath, json);
            });

            // Commit only a still-current snapshot. The final rename is deliberately
            // kept on the dispatcher; it is a short same-volume metadata operation.
            if (CanContinueAutosave(snapshotRevision))
            {
                File.Move(temporaryPath, AutosavePath, true);
                temporaryPath = null;
                if (_autosaveRevision == snapshotRevision)
                    _autosaveDirty = false;
            }
            if (AutoSaveStatus is not null)
                AutoSaveStatus.Text = _autosaveDirty ? "Unsaved changes" : "Saved locally";
        }
        catch (OperationCanceledException)
        {
            // Application shutdown or a superseded snapshot: leave the dirty flag set.
        }
        catch (InvalidOperationException)
        {
            // A world edit invalidated the dictionary enumerator. Retry on a later idle tick.
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
        }
        catch
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Auto-save unavailable";
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); } catch { }
            }
            _autosaveInProgress = false;
        }
    }

    private bool CanContinueAutosave(int expectedRevision)
    {
        return !_renderShutdown.IsCancellationRequested &&
            !_loadingProject && !_isInteractive &&
            expectedRevision == _autosaveRevision &&
            Volatile.Read(ref _activeChunkBuildJobs) == 0 &&
            !_editTimer.IsEnabled && _placeQueue.Count == 0 &&
            _breakQueue.Count == 0 && _pendingRenderCells.Count == 0 &&
            (DateTime.UtcNow - _lastChangeTime).TotalSeconds >= 12.0 &&
            !IsPlayerRecentlyActive();
    }

    private async Task<List<BlockDto>?> CreateAutosaveBlockSnapshotAsync(int expectedRevision)
    {
        const int batchSize = 2048;
        var blocks = new List<BlockDto>(Math.Min(_voxels.Count, batchSize));
        using var enumerator = _voxels.GetEnumerator();
        int copied = 0;
        while (enumerator.MoveNext())
        {
            var pair = enumerator.Current;
            blocks.Add(new BlockDto
            {
                X = pair.Key.X,
                Y = pair.Key.Y,
                Z = pair.Key.Z,
                Id = pair.Value.Id
            });
            copied++;

            if (copied % batchSize == 0)
            {
                if (!CanContinueAutosave(expectedRevision)) return null;
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (!CanContinueAutosave(expectedRevision)) return null;
            }
        }
        return CanContinueAutosave(expectedRevision) ? blocks : null;
    }

    private void ScheduleAutosave()
    {
        if (_loadingProject) return;
        _autosaveDirty = true;
        _autosaveRevision++;
        _lastChangeTime = DateTime.UtcNow;
        if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
    }

    private void SaveProjectToAutosave()
    {
        if (_loadingProject || !_autosaveDirty && File.Exists(AutosavePath)) return;
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            string json = JsonSerializer.Serialize(CreateProjectDto(), JsonOptions);
            string temporaryPath = AutosavePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, AutosavePath, true);
            _autosaveDirty = false;
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Saved locally";
        }
        catch { if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Auto-save unavailable"; }
    }

}
