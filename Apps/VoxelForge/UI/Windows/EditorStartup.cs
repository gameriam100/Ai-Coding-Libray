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

        ProjectDto? autosave = Demo7EngineMode.Active ? null : await ReadLatestWorldStateAsync();
        if (_renderShutdown.IsCancellationRequested) return;
        bool restored = false;
        if (autosave is not null)
        {
            try
            {
                ApplyProjectDto(autosave);
                AutoSaveStatus.Text = "Restored last autosave";
                restored = true;
            }
            catch { }
        }
        if (!restored && !Demo7EngineMode.Active)
        {
            _autosaveChunkFiles = null;
            _voxels.Clear();
            _smallVoxels.Clear();
            _collisionOccupancy.Clear();
            CreateStarterBuild();
            RebuildWorldVisuals();
        }
        else if (Demo7EngineMode.Active)
        {
            AutoSaveStatus.Text = "Demo 7 starter world";
        }

        // World autosaves carry legacy UI preferences; the user-level settings file
        // must take precedence so preferences survive changing or restoring worlds.
        LoadUserSettings();
        _favoriteIds.Clear();
        _recentIds.Clear();
        LoadQuickAccess();
        MemoryBudget.ConfigureMemoryLimit(_memoryBudgetGb);
        UpdateFramePacingSettings();
        SyncUiFromState();
        UpdateSelectionInfo();
        UpdateStats();
        RenderQuickAccess();
        PopulateBlockPalette();
        OpenMenuSection(_activeTab);
        _editorStateInitialized = true;
        // Position the camera from the loaded world before choosing the first
        // streaming priority. This ensures the initial chunks are queued nearby.
        ResetCamera();
        if (!Demo7EngineMode.Active)
        {
            UpdateChunkVisibility(true);
            UpdatePreview(GetCurrentRendererPointerPosition(), minimumIntervalMilliseconds: 0);
            if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
            _autosaveTimer.Start();
            if (autosave is null) ScheduleAutosave();
        }
        UpdateViewportHudVisibility();
        UpdateSelectionInfo();
        SaveUserSettings();
        if (Demo7EngineMode.Active)
            ShowStatus("Demo 7 engine ready: left-click breaks, right-click places, middle-click picks, middle-drag orbits. Number keys select the hotbar block.");
        InitializePositionalAudio();
    }

}
