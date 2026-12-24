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

        string worldFilePath = WorldFilePath(_activeWorldId);
        DateTime autosaveWriteTime = File.Exists(AutosaveManifestPath)
            ? File.GetLastWriteTimeUtc(AutosaveManifestPath)
            : File.Exists(LegacyAutosaveManifestPath)
                ? File.GetLastWriteTimeUtc(LegacyAutosaveManifestPath)
                : File.Exists(AutosavePath)
                    ? File.GetLastWriteTimeUtc(AutosavePath)
                    : DateTime.MinValue;
        bool worldSnapshotIsNewer = File.Exists(worldFilePath) &&
            File.GetLastWriteTimeUtc(worldFilePath) > autosaveWriteTime;

        ProjectDto? autosave = null;
        if (worldSnapshotIsNewer)
        {
            try { autosave = await Task.Run(() => ReadProjectFile(worldFilePath)); } catch { }
            if (autosave is null)
                autosave = await ReadAutosaveAsync();
        }
        else
        {
            autosave = await ReadAutosaveAsync();
            if (autosave is null && File.Exists(worldFilePath))
            {
                try { autosave = await Task.Run(() => ReadProjectFile(worldFilePath)); } catch { }
            }
        }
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
        UpdateChunkVisibility(true);
        UpdatePreview(GetCurrentRendererPointerPosition(), minimumIntervalMilliseconds: 0);
        UpdateViewportHudVisibility();
        UpdateSelectionInfo();
        if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
        try { await SaveActiveWorldSnapshotAsync(); } catch { }
        _autosaveTimer.Start();
        InitializePositionalAudio();
    }

}
