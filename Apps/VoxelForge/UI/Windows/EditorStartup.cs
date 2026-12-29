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
    internal event EventHandler? StartupReady;

    private void NotifyStartupReady() => StartupReady?.Invoke(this, EventArgs.Empty);

    private async void InitializeEditorAfterFirstPaint()
    {
        if (_editorInitializationStarted || _renderShutdown.IsCancellationRequested) return;
        _editorInitializationStarted = true;
        LoadQuickAccess();
        LoadStructures();
        Task worldLibraryTask = InitializeWorldLibraryAsync();
        Task waypointsTask = LoadWaypointsAsync();
        await Task.WhenAll(worldLibraryTask, waypointsTask);
        if (_renderShutdown.IsCancellationRequested || _exitPersistenceDisabled) return;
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
        ScheduleInitialGpuChunkRetry();
        UpdatePreview(GetCurrentRendererPointerPosition(), minimumIntervalMilliseconds: 0);
        UpdateViewportHudVisibility();
        UpdateSelectionInfo();
        if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
        _autosaveTimer.Start();
        SaveUserSettings();
        if (autosave is null) ScheduleAutosave();
        InitializePositionalAudio();
    }

    /// <summary>
    /// Some first-join ray/3D chunk uploads are refused while the initial GPU pools
    /// and view budget are settling. Once the first upload wave is idle, retry those
    /// refused chunks once; this is deliberately bounded and cannot create a retry loop.
    /// </summary>
    private void ScheduleInitialGpuChunkRetry()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        int idleTicks = 0, elapsedTicks = 0;
        bool retriedRefusedChunks = false;
        timer.Tick += (_, _) =>
        {
            if (_renderShutdown.IsCancellationRequested || !_editorStateInitialized ||
                Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                timer.Stop();
                return;
            }

            elapsedTicks++;

            // Startup has several asynchronous stages: candidate gathering/sorting,
            // dispatcher visibility work, CPU mesh builds, then render-thread GPU uploads.
            // An empty build/upload queue alone is not proof that startup has finished:
            // the priority sort may not have published its candidate list yet.
            bool streamingBusy = _chunkPrioritySortPending ||
                Volatile.Read(ref _chunkVisibilityUpdatePending) != 0 ||
                _chunkBuildQueueDirty || _chunkStreamingTimer.IsEnabled ||
                Volatile.Read(ref _activeChunkBuildJobs) > 0 ||
                _chunkBuildCancellations.Count > 0 ||
                _renderBackend.PendingChunkUploadCount > 0;

            if (streamingBusy)
                idleTicks = 0;
            else
                idleTicks++;

            // Require a full second of quiescence after the final startup upload. This
            // allows renderer eviction callbacks to reach the UI thread before retrying.
            if (idleTicks < 4)
            {
                if (elapsedTicks < 240) return;
                timer.Stop();
                System.Diagnostics.Trace.WriteLine(
                    "Initial GPU chunk retry skipped: startup streaming did not become idle within 60 seconds.");
                NotifyStartupReady();
                return;
            }

            if (_chunkMeshesRefused.Count > 0 && !retriedRefusedChunks)
            {
                retriedRefusedChunks = true;
                int refusedBeforeRetry = _chunkMeshesRefused.Count;
                RetryRefusedChunks();
                UpdateChunkVisibility(true);
                idleTicks = 0;
                elapsedTicks = 0;
                System.Diagnostics.Trace.WriteLine(
                    $"Initial GPU chunk retry queued after startup settled: {refusedBeforeRetry} refused chunks.");
                return;
            }

            timer.Stop();
            NotifyStartupReady();
        };
        timer.Start();
    }

}
