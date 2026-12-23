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
                EditorMode = _editorMode, SelectionModeEnabled = _selectionModeEnabled,
                DrawingPlane = _drawingPlane, BrushShape = _brushShape, BrushSize = _brushSize,
                BuildSpeed = _buildSpeed, PlaceSpeed = _placeSpeed, MirrorX = _mirrorX, MirrorY = _mirrorY,
                ConnectedBlocks = _connectedBlocks,
                MoveSpeed = _moveSpeed, MouseSensitivity = _mouseSensitivity,
                FieldOfView = _fieldOfView, BlockRange = _blockRange, InfiniteRange = _infiniteRange,
                NoClip = _noClip, TwoDMode = _twoDMode, PlaceSounds = _placeSounds, BreakSounds = _breakSounds,
                Particles = _particlesEnabled, EffectsVolume = _effectsVolume, IsPinned = _isPinned,
                ActiveTab = _activeTab,
                ActiveWorldId = _activeWorldId,
                MaxFrameRate = _maxFrameRate,
                AntiAliasingSamples = _antiAliasingSamples,
                RenderDistanceBlocks = _renderDistanceBlocks,
                VerticalRenderDistanceChunks = _verticalRenderDistanceChunks,
                RenderResolutionScale = _renderResolutionScale,
                RenderScaleMigrationVersion = 1,
                VisualQualityMigrationVersion = 4,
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
                MicrovoxelLodEnabled = _microvoxelLodEnabled,
                RenderParticlesEnabled = _renderParticlesEnabled,
                RenderEditorOverlaysEnabled = _renderEditorOverlaysEnabled,
                AdaptiveMeshWorkersEnabled = _adaptiveMeshWorkersEnabled,
                EmergencyFallbackEnabled = _emergencyFallbackEnabled,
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
            _activeWorldId = data.ActiveWorldId ?? "";
            _brushMode = data.BrushMode; _drawingPlane = data.DrawingPlane; _brushShape = data.BrushShape;
            _editorMode = data.EditorMode is "Vanilla" or "Drawing" or "Painting" or "Structures" or "3D Blocks"
                ? data.EditorMode
                : data.BrushMode switch { "Drawing" => "Drawing", "Paint" => "Painting", _ => "Vanilla" };
            _selectionModeEnabled = data.SelectionModeEnabled;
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
            _maxFrameRate = FrameRateOptions.Contains(data.MaxFrameRate) ? data.MaxFrameRate : 60;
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
            _renderVoidEnabled = restoreWorldRenderDefaults || data.RenderVoidEnabled;
            _renderFloorEnabled = restoreWorldRenderDefaults || data.RenderFloorEnabled;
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
            _microvoxelLodEnabled = data.MicrovoxelLodEnabled;
            _renderParticlesEnabled = data.RenderParticlesEnabled;
            _renderEditorOverlaysEnabled = restorePreviewOverlayDefaults || data.RenderEditorOverlaysEnabled;
            _adaptiveMeshWorkersEnabled = data.AdaptiveMeshWorkersEnabled;
            _emergencyFallbackEnabled = data.EmergencyFallbackEnabled;
            _memoryBudgetGb = Math.Clamp(data.MemoryBudgetGb, 1, 2);
            _graphicsPreset = data.GraphicsPreset is "Low" or "Medium" or "High" or "Very High" or "Custom"
                ? data.GraphicsPreset
                : "Custom";
            _graphicsPresetInitialized = true;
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
            if (_blocks.Any(b => b.Id == data.SelectedBlockId)) SelectedBlock = FindBlock(data.SelectedBlockId);
            if (applyVisualDefaults || restoreWorldRenderDefaults || restorePreviewOverlayDefaults) SaveUserSettings();
        }
        catch (Exception exception)
        {
            LogUserSettingsFailure("load", exception);
        }
    }

    private void SyncUiFromState()
    {
        _suppressUiEvents = true;
        BrushModeBox.SelectedIndex = _brushMode switch { "Drawing" => 1, "Paint" => 2, _ => 0 };
        EditorModeBox.SelectedItem = EditorModeBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Content?.ToString() == _editorMode);
        SelectionModeBox.IsChecked = _selectionModeEnabled;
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
        MicrovoxelLodBox.IsChecked = _microvoxelLodEnabled;
        RenderParticlesBox.IsChecked = _renderParticlesEnabled;
        RenderEditorOverlaysBox.IsChecked = _renderEditorOverlaysEnabled;
        AdaptiveMeshWorkersBox.IsChecked = _adaptiveMeshWorkersEnabled;
        EmergencyFallbackBox.IsChecked = _emergencyFallbackEnabled;
        MemoryBudgetSlider.Value = _memoryBudgetGb;
        MemoryBudgetValue.Text = $"{_memoryBudgetGb} GB";
        SkyTimeSpeedBox.SelectedItem = SkyTimeSpeedBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == _savedSkyTimeSpeed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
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
        ApplyEditorModeLayout();
        ApplySelectionModeLayout();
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

    private async Task<ProjectDto?> ReadAutosaveAsync()
    {
        bool allowLegacyMigration = _legacyWorldMigrationPending;
        var loaded = await Task.Run(() =>
        {
            try
            {
                bool hasManifest = File.Exists(AutosaveManifestPath);
                bool useLegacyManifest = !hasManifest && allowLegacyMigration && File.Exists(LegacyAutosaveManifestPath);
                bool hasLegacyJson = allowLegacyMigration && File.Exists(AutosavePath);
                string manifestPath = hasManifest ? AutosaveManifestPath : LegacyAutosaveManifestPath;
                string chunksFolder = hasManifest ? AutosaveChunksFolder : LegacyAutosaveChunksFolder;

                bool shouldReadManifest = hasManifest ||
                    (useLegacyManifest && (!hasLegacyJson || File.GetLastWriteTimeUtc(manifestPath) >= File.GetLastWriteTimeUtc(AutosavePath)));
                if (shouldReadManifest)
                {
                    var manifest = JsonSerializer.Deserialize<AutosaveManifest>(File.ReadAllText(manifestPath), JsonOptions);
                    if (manifest?.Metadata is not null && manifest.ChunkFiles is not null)
                    {
                        ProjectDto dto = manifest.Metadata;
                        dto.Blocks ??= [];
                        foreach (KeyValuePair<string, string> entry in manifest.ChunkFiles)
                        {
                            string fileName = entry.Value;
                            if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName)
                                throw new InvalidDataException("Invalid autosave chunk filename.");
                            string chunkPath = Path.Combine(chunksFolder, fileName);
                            if (!File.Exists(chunkPath)) throw new InvalidDataException("An autosave chunk file is missing.");
                            var chunk = JsonSerializer.Deserialize<AutosaveChunkFile>(File.ReadAllText(chunkPath), JsonOptions);
                            if (chunk?.Spans is null) throw new InvalidDataException("An autosave chunk file is invalid.");
                            foreach (AutosaveSpanDto span in chunk.Spans)
                            {
                                if (span.Length < 1 || span.Length > 256 || span.StartY < 0 || string.IsNullOrWhiteSpace(span.BlockId))
                                    throw new InvalidDataException("An autosave chunk span is invalid.");
                                if ((long)dto.Blocks.Count + span.Length > 2_000_000)
                                    throw new InvalidDataException("The autosave contains too many blocks.");
                                for (int offset = 0; offset < span.Length; offset++)
                                    dto.Blocks.Add(new BlockDto { X = span.X, Y = checked(span.StartY + offset), Z = span.Z, Id = span.BlockId });
                            }
                        }
                        return (Dto: dto, Files: hasManifest ? manifest.ChunkFiles : null);
                    }
                }

                if (!hasLegacyJson) return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                var legacy = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(AutosavePath), JsonOptions);
                if (legacy is null) return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                legacy.Blocks ??= [];
                legacy.SmallBlocks ??= [];
                if (legacy.Blocks.Count == 0 && legacy.ChunkCount == 0)
                    return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                return (Dto: legacy, Files: (Dictionary<string, string>?)null);
            }
            catch
            {
                try
                {
                    if (!allowLegacyMigration || !File.Exists(AutosavePath))
                        return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                    var legacy = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(AutosavePath), JsonOptions);
                    if (legacy is null) return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                    legacy.Blocks ??= [];
                    legacy.SmallBlocks ??= [];
                    return (Dto: legacy, Files: (Dictionary<string, string>?)null);
                }
                catch { return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null); }
            }
        });

        _autosaveChunkFiles = loaded.Files is null ? null : new Dictionary<string, string>(loaded.Files, StringComparer.Ordinal);
        if (allowLegacyMigration)
        {
            _legacyWorldMigrationPending = false;
            try { if (File.Exists(LegacyMigrationMarkerPath)) File.Delete(LegacyMigrationMarkerPath); } catch { }
        }
        return loaded.Dto;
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
        if (_loadingProject || _isBuildingCustomBlock || !_autosaveDirty || _autosaveInProgress) return;
        if (_isInteractive || Volatile.Read(ref _activeChunkBuildJobs) > 0) return;
        if (IsPlayerRecentlyActive() || _editTimer.IsEnabled ||
            _placeQueue.Count > 0 || _breakQueue.Count > 0 || _pendingRenderCells.Count > 0) return;
        if ((DateTime.UtcNow - _lastChangeTime).TotalSeconds < 12.0) return;

        _autosaveInProgress = true;
        string? manifestTemporaryPath = null;
        var newlyWrittenFiles = new List<string>();
        bool manifestCommitted = false;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            int snapshotRevision = _autosaveRevision;
            if (!CanContinueAutosave(snapshotRevision)) return;

            // Only dirty RLE chunk columns are copied. The first chunked save
            // creates a complete baseline; subsequent saves touch changed chunks only.
            IReadOnlyList<RleVoxelWorld.AutosaveChunkSnapshot> chunks =
                _voxels.CaptureAutosaveChunkSnapshots(includeAll: _autosaveChunkFiles is null);
            var updatedFiles = _autosaveChunkFiles is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(_autosaveChunkFiles, StringComparer.Ordinal);

            foreach (var chunk in chunks)
            {
                if (chunk.Spans.Length == 0)
                {
                    updatedFiles.Remove(chunk.Key);
                    continue;
                }

                string fileName = $"{chunk.Key}.{Guid.NewGuid():N}.json";
                string finalPath = Path.Combine(AutosaveChunksFolder, fileName);
                string tempPath = finalPath + ".tmp";
                newlyWrittenFiles.Add(finalPath);
                newlyWrittenFiles.Add(tempPath);
                var chunkFile = new AutosaveChunkFile
                {
                    Spans = chunk.Spans.Select(span => new AutosaveSpanDto
                    {
                        X = span.X, Z = span.Z, StartY = span.StartY,
                        Length = span.Length, BlockId = span.BlockId
                    }).ToList()
                };
                string chunkJson = JsonSerializer.Serialize(chunkFile, JsonOptions);
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(AutosaveChunksFolder);
                    File.WriteAllText(tempPath, chunkJson);
                    File.Move(tempPath, finalPath, true);
                });
                updatedFiles[chunk.Key] = fileName;
                if (!CanContinueAutosave(snapshotRevision)) return;
            }

            var manifest = new AutosaveManifest
            {
                Metadata = CreateProjectDto(includeBlocks: false),
                ChunkFiles = updatedFiles
            };
            string manifestJson = await Task.Run(() => JsonSerializer.Serialize(manifest, JsonOptions));
            if (!CanContinueAutosave(snapshotRevision)) return;

            manifestTemporaryPath = AutosaveManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string manifestWritePath = manifestTemporaryPath;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(AppDataFolder);
                File.WriteAllText(manifestWritePath, manifestJson);
            });

            // The manifest is the commit point. Until this atomic rename, the
            // previous manifest continues to reference the previous complete chunks.
            if (CanContinueAutosave(snapshotRevision))
            {
                File.Move(manifestTemporaryPath, AutosaveManifestPath, true);
                manifestTemporaryPath = null;
                manifestCommitted = true;
                _autosaveChunkFiles = updatedFiles;
                _voxels.AcknowledgeAutosaveChunks(chunks);
                if (_autosaveRevision == snapshotRevision)
                    _autosaveDirty = false;

                CleanupAutosaveChunkFiles(updatedFiles);
            }

            if (AutoSaveStatus is not null)
                AutoSaveStatus.Text = _autosaveDirty ? "Unsaved changes" : "Saved locally";
        }
        catch (OperationCanceledException)
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
        }
        catch (InvalidOperationException)
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
        }
        catch
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Auto-save unavailable";
        }
        finally
        {
            if (!manifestCommitted)
                foreach (string path in newlyWrittenFiles) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
            if (manifestTemporaryPath is not null)
            {
                try { File.Delete(manifestTemporaryPath); } catch { }
            }
            _autosaveInProgress = false;
        }
    }

    private bool CanContinueAutosave(int expectedRevision)
    {
        return !_renderShutdown.IsCancellationRequested &&
            !_loadingProject && !_isBuildingCustomBlock && !_isInteractive &&
            expectedRevision == _autosaveRevision &&
            Volatile.Read(ref _activeChunkBuildJobs) == 0 &&
            !_editTimer.IsEnabled && _placeQueue.Count == 0 &&
            _breakQueue.Count == 0 && _pendingRenderCells.Count == 0 &&
            (DateTime.UtcNow - _lastChangeTime).TotalSeconds >= 12.0 &&
            !IsPlayerRecentlyActive();
    }

    private void ScheduleAutosave()
    {
        if (_loadingProject || _isBuildingCustomBlock) return;
        _autosaveDirty = true;
        _autosaveRevision++;
        _lastChangeTime = DateTime.UtcNow;
        if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
    }

    private void SaveProjectToAutosave()
    {
        if (_loadingProject || _isBuildingCustomBlock || !_autosaveDirty && File.Exists(AutosaveManifestPath)) return;
        try
        {
            IReadOnlyList<RleVoxelWorld.AutosaveChunkSnapshot> chunks =
                _voxels.CaptureAutosaveChunkSnapshots(includeAll: _autosaveChunkFiles is null);
            var updatedFiles = _autosaveChunkFiles is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(_autosaveChunkFiles, StringComparer.Ordinal);

            Directory.CreateDirectory(AutosaveChunksFolder);
            foreach (var chunk in chunks)
            {
                if (chunk.Spans.Length == 0)
                {
                    updatedFiles.Remove(chunk.Key);
                    continue;
                }

                string fileName = $"{chunk.Key}.{Guid.NewGuid():N}.json";
                string finalPath = Path.Combine(AutosaveChunksFolder, fileName);
                string temporaryChunkPath = finalPath + ".tmp";
                var chunkFile = new AutosaveChunkFile
                {
                    Spans = chunk.Spans.Select(span => new AutosaveSpanDto
                    {
                        X = span.X, Z = span.Z, StartY = span.StartY,
                        Length = span.Length, BlockId = span.BlockId
                    }).ToList()
                };
                File.WriteAllText(temporaryChunkPath, JsonSerializer.Serialize(chunkFile, JsonOptions));
                File.Move(temporaryChunkPath, finalPath, true);
                updatedFiles[chunk.Key] = fileName;
            }

            var manifest = new AutosaveManifest
            {
                Metadata = CreateProjectDto(includeBlocks: false),
                ChunkFiles = updatedFiles
            };
            string temporaryManifestPath = AutosaveManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporaryManifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
            File.Move(temporaryManifestPath, AutosaveManifestPath, true);

            _autosaveChunkFiles = updatedFiles;
            _voxels.AcknowledgeAutosaveChunks(chunks);
            _autosaveDirty = false;
            CleanupAutosaveChunkFiles(updatedFiles);
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Saved locally";
        }
        catch { if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Auto-save unavailable"; }
    }

    private void CleanupAutosaveChunkFiles(IReadOnlyDictionary<string, string> retainedFiles)
    {
        try
        {
            if (!Directory.Exists(AutosaveChunksFolder)) return;
            var retained = retainedFiles.Values.ToHashSet(StringComparer.Ordinal);
            foreach (string path in Directory.EnumerateFiles(AutosaveChunksFolder))
            {
                string name = Path.GetFileName(path);
                if (!name.EndsWith(".tmp", StringComparison.Ordinal) && retained.Contains(name)) continue;
                try { File.Delete(path); } catch { }
            }
        }
        catch { }
    }

    private sealed class AutosaveManifest
    {
        public ProjectDto Metadata { get; set; } = new();
        public Dictionary<string, string> ChunkFiles { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class AutosaveChunkFile
    {
        public List<AutosaveSpanDto> Spans { get; set; } = [];
    }

    private sealed class AutosaveSpanDto
    {
        public int X { get; set; }
        public int Z { get; set; }
        public int StartY { get; set; }
        public int Length { get; set; }
        public string BlockId { get; set; } = "";
    }

}
