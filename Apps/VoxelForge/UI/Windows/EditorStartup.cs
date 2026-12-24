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
        // Restore the active world id from settings before world/autosave paths are resolved.
        TryPeekActiveWorldIdFromSettings();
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
            ScheduleAutosave();
        }
        else
        {
            // Restored content is already durable; do not treat load as a pending edit.
            _voxels.AcknowledgeAllChanges();
            _autosaveDirty = false;
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Saved locally";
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
        // Keep the binary world snapshot aligned with the restored world so a
        // later load can fall back to world.vxf if the chunked autosave is missing.
        try { await SaveActiveWorldSnapshotAsync(); } catch { }
        _autosaveTimer.Start();
        InitializePositionalAudio();
    }

    private void TryPeekActiveWorldIdFromSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "ActiveWorldId", StringComparison.OrdinalIgnoreCase)) continue;
                string? id = property.Value.GetString();
                if (!string.IsNullOrWhiteSpace(id) && Guid.TryParseExact(id, "N", out _))
                    _activeWorldId = id;
                break;
            }
        }
        catch { }
    }

}
