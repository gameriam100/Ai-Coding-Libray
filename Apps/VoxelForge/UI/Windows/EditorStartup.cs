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

public partial class MainWindow : Window
{
    private async void InitializeEditorAfterFirstPaint()
    {
        if (_editorInitializationStarted || _renderShutdown.IsCancellationRequested) return;
        _editorInitializationStarted = true;
        LoadQuickAccess();
        InitializeWorldLibrary();
        LoadStructures();
        LoadWaypoints();
        InitializeWorldView();

        _editHistory.SetBudget(HistoryBudgetBytes(), HistoryCost);
        _editHistory.Cleared += AttachHistoryJournal;
        WorldRead read = await ReadLatestWorldStateAsync(_activeWorldId, _legacyWorldMigrationPending);
        // Closing already: apply and write nothing.
        if (_renderShutdown.IsCancellationRequested || _exitPersistenceDisabled) return;
        ProjectDto? autosave = read.Project;
        _worldReadFailed = read.Failed;
        _autosaveChunkFiles = read.ChunkFiles;
        _legacyWorldMigrationPending = false;
        bool restored = false;
        if (autosave is not null)
        {
            try
            {
                ApplyProjectDto(autosave);
                AutoSaveStatus.Text = "Restored";
                restored = true;
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"World not loaded: {exception}");
                _worldReadFailed = true;
            }
        }
        // Whatever was not restored completely is copied before the first save.
        if (_worldReadFailed || (restored && _loadSkipped > 0)) BackUpActiveWorld();
        if (!restored)
        {
            _autosaveChunkFiles = null;
            _voxels.Clear();
            _smallVoxels.Clear();
            _collisionOccupancy.Clear();
            CreateStarterBuild();
            RebuildWorldVisuals();
        }

        // World autosaves carry legacy UI preferences; the user-level settings file
        // must take precedence so preferences survive changing or restoring worlds.
        LoadUserSettings();
        // The saved values may be from another graphics card than the one tuned for.
        if (_graphicsPreset == "Auto" && _gpuTuned) ApplyGraphicsPreset(saveSettings: false);
        _favoriteIds.Clear();
        _recentIds.Clear();
        LoadQuickAccess();
        // Old files may list the hidden colour blocks; they are not tiles of their own.
        var hidden = _blocks.Where(block => block.IsHidden).Select(block => block.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _favoriteIds.ExceptWith(hidden);
        foreach (string id in _recentIds.Where(hidden.Contains).ToList()) _recentIds.Remove(id);
        MemoryBudget.ConfigureMemoryLimit(_memoryBudgetGb);
        UpdateFramePacingSettings();
        SyncUiFromState();
        UpdateSelectionInfo();
        UpdateStats();
        RenderQuickAccess();
        PopulateBlockPalette();
        // An empty Stars tab shows a new player nothing to build with. Chosen here, once:
        // until now the stars could still be the world file's, not the player's.
        if (!_favoriteIds.Any(id => QuickBlock(id) is not null)) ShowCategory("terrain");
        OpenMenuSection(_activeTab);
        _editorStateInitialized = true;
        // A restored world already contains the exact saved player camera pose.
        // ResetCamera is only for a genuinely new/empty world; calling it after
        // ApplyProjectDto overwrote the saved position and aimed streaming elsewhere.
        if (!restored)
            ResetCamera();
        else
            UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: true);
        // Run a fresh initial visibility pass after the saved pose and world indexes
        // are both in place, so 3D/ray chunks are queued around the actual join point.
        UpdateChunkVisibility(true);
        UpdatePreview(GetCurrentRendererPointerPosition(), minimumIntervalMilliseconds: 0);
        UpdateViewportHudVisibility();
        UpdateSelectionInfo();
        if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
        _autosaveTimer.Start();
        SaveUserSettings();
        if (autosave is null) ScheduleAutosave();
        InitializePositionalAudio();
    }

}
