using System.Diagnostics;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private const long MaximumWorldArchiveBytes = 512L * 1024 * 1024;
    private readonly ObservableCollection<WorldRecord> _worlds = new();
    private readonly ObservableCollection<WorldRecord> _visibleWorlds = new();
    private string _activeWorldId = "";
    private bool _legacyWorldMigrationPending;

    private string WorldsFolder => Path.Combine(AppDataFolder, "Worlds");
    private string LegacyAutosaveChunksFolder => Path.Combine(AppDataFolder, "AutosaveChunks");
    private string LegacyAutosaveManifestPath => Path.Combine(AppDataFolder, "autosave.manifest.json");
    private string LegacyMigrationMarkerPath => Path.Combine(WorldsFolder, ".legacy-migration-pending");
    private string ActiveWorldFolder => WorldFolder(_activeWorldId);
    private string AutosaveChunksFolder => ChunksFolderOf(_activeWorldId);
    private string AutosaveManifestPath => ManifestPathOf(_activeWorldId);
    private string ChunksFolderOf(string id) => Path.Combine(WorldFolder(id), "AutosaveChunks");
    private string ManifestPathOf(string id) => Path.Combine(WorldFolder(id), "autosave.manifest.json");

    /// <summary>Every change of the open world goes through this.</summary>
    private readonly WorldSwitchGate _worldGate = new();

    /// <summary>Says why in the status. Ask again after every dialog.</summary>
    private bool CanSwitchWorld()
    {
        string? refusal = !_editorStateInitialized ? "Loading"
            : _isBuildingCustomBlock ? "Leave Maker"
            : _worldGate.IsBusy ? "Busy"
            : null;
        if (refusal is not null) ShowStatus(refusal);
        return refusal is null;
    }

    private IDisposable? TryBeginWorldSwitch() => CanSwitchWorld() ? _worldGate.TryEnter() : null;

    private string WorldFolder(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException("The world identifier is invalid.");
        return Path.Combine(WorldsFolder, id);
    }

    private string WorldFilePath(string id) => Path.Combine(WorldFolder(id), "world.vxf");
    private string WorldMetadataPath(string id) => Path.Combine(WorldFolder(id), "world.json");

    private async Task InitializeWorldLibraryAsync()
    {
        var result = await Task.Run(() =>
        {
            Directory.CreateDirectory(WorldsFolder);
            var worlds = new List<WorldRecord>();
            foreach (string folder in Directory.EnumerateDirectories(WorldsFolder))
            {
                try
                {
                    string id = Path.GetFileName(folder);
                    if (!Guid.TryParseExact(id, "N", out _)) continue;
                    string metadataPath = Path.Combine(folder, "world.json");
                    if (!File.Exists(metadataPath)) continue;
                    WorldRecord? record = JsonSerializer.Deserialize<WorldRecord>(File.ReadAllText(metadataPath), JsonOptions);
                    if (record is null || record.Id != id || string.IsNullOrWhiteSpace(record.Name)) continue;
                    worlds.Add(record);
                }
                catch { }
            }

            bool migrationPending;
            if (worlds.Count == 0)
            {
                migrationPending = true;
                File.WriteAllText(LegacyMigrationMarkerPath, "pending");
                var firstWorld = new WorldRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "My World",
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow
                };
                worlds.Add(firstWorld);
                SaveWorldMetadata(firstWorld);
            }
            else
            {
                migrationPending = File.Exists(LegacyMigrationMarkerPath);
            }

            return (Worlds: worlds, MigrationPending: migrationPending);
        });

        if (_renderShutdown.IsCancellationRequested || _exitPersistenceDisabled) return;
        _worlds.Clear();
        foreach (WorldRecord world in result.Worlds) _worlds.Add(world);
        _legacyWorldMigrationPending = result.MigrationPending;

        if (!_worlds.Any(world => world.Id == _activeWorldId))
            _activeWorldId = _worlds[0].Id;

        WorldsListBox.ItemsSource = _visibleWorlds;
        FilterWorlds();
        SaveUserSettingsNow();
    }

    private void SaveWorldMetadata(WorldRecord world)
    {
        if (_exitPersistenceDisabled) return;
        Directory.CreateDirectory(WorldFolder(world.Id));
        string path = WorldMetadataPath(world.Id);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(world, JsonOptions));
        File.Move(temporaryPath, path, true);
    }

    private void FilterWorlds()
    {
        string query = WorldSearchBox?.Text?.Trim() ?? "";
        _visibleWorlds.Clear();
        foreach (WorldRecord world in _worlds
            .Where(world => query.Length == 0 || world.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(world => world.Name, StringComparer.OrdinalIgnoreCase))
            _visibleWorlds.Add(world);

        if (WorldsListBox is not null)
            WorldsListBox.SelectedItem = _visibleWorlds.FirstOrDefault(world => world.Id == _activeWorldId)
                ?? _visibleWorlds.FirstOrDefault();
    }

    private void WorldSearchBox_TextChanged(object sender, TextChangedEventArgs e) => FilterWorlds();

    private string? PromptForWorldName(string title, string initialName) =>
        TouchDialog.Prompt(this, UiScale, title, initialName);

    private async void CreateWorld_Click(object sender, RoutedEventArgs e)
    {
        if (!CanSwitchWorld()) return;
        string? name = PromptForWorldName("Create world", $"World {_worlds.Count + 1}");
        if (string.IsNullOrWhiteSpace(name)) return;
        using IDisposable? gate = TryBeginWorldSwitch();
        if (gate is null) return;
        name = name.Length > 64 ? name[..64] : name;
        try
        {
            var world = new WorldRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };
            var empty = new WorldRead(new ProjectDto { Blocks = [], SmallBlocks = [] }, false, null);
            if (!await ReplaceWorldAsync(world.Id, empty, () =>
                {
                    SaveWorldMetadata(world);
                    _worlds.Add(world);
                })) return;
            ExportNameBox.Text = world.Name;
            SaveUserSettingsNow();
            await SaveActiveWorldSnapshotAsync();
            FilterWorlds();
            WorldsListBox.SelectedItem = world;
            ShowStatus("Created");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Create failed: {ex}");
            ShowStatus("Create failed");
        }
    }

    private void RenameWorld_Click(object sender, RoutedEventArgs e)
    {
        if (WorldsListBox.SelectedItem is not WorldRecord world || !CanSwitchWorld()) return;
        string? name = PromptForWorldName("Rename world", world.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        using IDisposable? gate = TryBeginWorldSwitch();
        if (gate is null || !_worlds.Contains(world)) return;
        name = name.Trim();
        if (name.Length > 64) name = name[..64];
        if (string.Equals(name, world.Name, StringComparison.Ordinal)) return;

        try
        {
            world.Name = name;
            world.UpdatedUtc = DateTime.UtcNow;
            SaveWorldMetadata(world);
            if (world.Id == _activeWorldId) ExportNameBox.Text = world.Name;
            FilterWorlds();
            WorldsListBox.SelectedItem = _visibleWorlds.FirstOrDefault(item => item.Id == world.Id);
            ShowStatus("Renamed");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Rename failed: {ex}");
            ShowStatus("Rename failed");
        }
    }
    private async void LoadWorld_Click(object sender, RoutedEventArgs e)
    {
        if (WorldsListBox.SelectedItem is not WorldRecord world) return;
        using IDisposable? gate = TryBeginWorldSwitch();
        if (gate is null) return;
        try
        {
            await LoadWorldAsync(world);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Load failed: {ex}");
            ShowStatus("Load failed");
        }
    }

    /// <summary>
    /// The caller holds the gate. Throws, leaving the open world and the files alone, when
    /// the world cannot be read. False when the window is closing.
    /// </summary>
    private async Task<bool> LoadWorldAsync(WorldRecord world)
    {
        if (world.Id == _activeWorldId) return true;

        // Read first: the open world stays open, editable and saved under its own id.
        WorldRead read = await ReadLatestWorldStateAsync(world.Id, includeLegacy: false);
        if (read.Project is null && read.Failed) throw new InvalidDataException("Unreadable world.");
        if (!await ReplaceWorldAsync(world.Id, read)) return false;

        SaveUserSettingsNow();
        ExportNameBox.Text = world.Name;
        world.UpdatedUtc = DateTime.UtcNow;
        SaveWorldMetadata(world);
        SaveUserSettingsNow();
        FilterWorlds();
        WorldsListBox.SelectedItem = world;
        if (_loadSkipped == 0 && !_worldReadFailed) ShowStatus("Loaded");
        return true;
    }

    /// <summary>
    /// Saves the open world, then puts <paramref name="read"/> in its place as world
    /// <paramref name="id"/>. The id and the blocks change in one turn of the UI thread.
    /// </summary>
    private async Task<bool> ReplaceWorldAsync(string id, WorldRead read, Action? prepare = null, bool unblock = true)
    {
        if (_exitPersistenceDisabled) return false;
        // Nothing still running may write into the next world.
        CancelActiveVolumeGeneration();
        _selectionOperationCancellation?.Cancel();
        CancelGhost();

        string previous = _activeWorldId;
        Exception? failure = null;
        bool replaced = await WorldSwitch.SaveThenReplaceAsync(
            () => _autosaveRevision,
            () => _autosaveInProgress || _autosaveBatchGate.IsBatchActive || _selectionOperationInProgress ||
                  _placeQueue.Count > 0 || _breakQueue.Count > 0 || _connectedActionTask is { IsCompleted: false },
            SaveOpenWorldAsync,
            () => _exitPersistenceDisabled,
            () =>
            {
                try
                {
                    prepare?.Invoke();
                    ApplyWorld(id, read, unblock);
                }
                catch (Exception exception)
                {
                    failure = exception;
                    _loadingProject = true; // the half replaced world is not saved
                }
            });
        if (failure is null) return replaced;

        try
        {
            _activeWorldId = previous;
            ApplyWorld(previous, await ReadLatestWorldStateAsync(previous, includeLegacy: false), unblock);
        }
        catch
        {
            _saveBlockedWorldId = previous;
            _loadingProject = false;
            throw;
        }
        throw new InvalidDataException("The world could not be applied.", failure);
    }

    private async Task SaveOpenWorldAsync()
    {
        if (_connectedActionTask is Task connected) await connected;
        while (_selectionOperationInProgress) await Task.Delay(10);
        DrainEdits();
        await FlushAutosaveAsync();
        await SaveActiveWorldSnapshotAsync();
    }

    private void DrainEdits()
    {
        FinalizePointerInteractions();
        while (_placeQueue.Count > 0) FlushEditQueue(_placeQueue, place: true, immediateBuild: false);
        while (_breakQueue.Count > 0) FlushEditQueue(_breakQueue, place: false, immediateBuild: false);
        FlushPendingEditChunkChanges(force: true);
    }

    private void ApplyWorld(string id, WorldRead read, bool unblock)
    {
        _activeWorldId = id;
        _legacyWorldMigrationPending = false;
        _autosaveChunkFiles = read.ChunkFiles;
        _autosaveDirty = false;
        _autosaveRevision++;
        _worldReadFailed = read.Failed;

        _loadingProject = true;
        try
        {
            if (_worldReadFailed) BackUpActiveWorld();
            ApplyProjectDto(read.Project ?? new ProjectDto { Blocks = [], SmallBlocks = [] });
            // No await up to here, so the queued autosave cannot have written yet.
            if (_loadSkipped > 0) BackUpActiveWorld();
            else if (!_worldReadFailed && unblock) UnblockSaving();
        }
        finally { _loadingProject = false; }
        if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
    }

    private async void DeleteWorld_Click(object sender, RoutedEventArgs e)
    {
        if (WorldsListBox.SelectedItem is not WorldRecord world || !CanSwitchWorld()) return;
        if (_worlds.Count <= 1)
        {
            ShowStatus("Keep one world");
            return;
        }
        if (!TouchDialog.Confirm(this, UiScale, $"Delete {world.Name}?")) return;
        using IDisposable? gate = TryBeginWorldSwitch();
        if (gate is null || !_worlds.Contains(world) || _worlds.Count <= 1) return;

        try
        {
            if (world.Id == _activeWorldId)
            {
                WorldRecord replacement = _worlds.First(item => item.Id != world.Id);
                if (!await LoadWorldAsync(replacement)) return;
            }

            string folder = WorldFolder(world.Id);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            _worlds.Remove(world);
            FilterWorlds();
            ShowStatus("Deleted");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Delete failed: {ex}");
            ShowStatus("Delete failed");
        }
    }

    private async Task SaveActiveWorldSnapshotAsync()
    {
        // An autosave already being written holds older state and must not end up newer than this.
        while (_autosaveInProgress && !_exitPersistenceDisabled) await Task.Delay(10);
        // Before startup has applied the world, or while one is replaced, _voxels is not this world.
        if (_exitPersistenceDisabled || !_editorStateInitialized || _loadingProject || _isBuildingCustomBlock ||
            string.IsNullOrWhiteSpace(_activeWorldId) || SavingBlocked)
            return;
        long snapshotStarted = Stopwatch.GetTimestamp();
        RleVoxelWorld.Snapshot snapshot = _voxels.CaptureSnapshot();
        ProjectDto metadata = CreateProjectDto(includeBlocks: false);
        _performancePhases.RecordAutosaveSnapshotPreparation(Stopwatch.GetElapsedTime(snapshotStarted).TotalMilliseconds);
        long writeStarted = Stopwatch.GetTimestamp();
        // No await since the capture: the file is dated by it, so a later autosave stays newer.
        await StampedFile.ReplaceAsync(WorldFilePath(_activeWorldId),
            stream => WriteBinaryProject(stream, metadata, snapshot));
        _performancePhases.RecordAutosaveBackgroundWrite(Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds);
    }

    private async void ExportWorldZip_Click(object sender, RoutedEventArgs e)
    {
        if (WorldsListBox.SelectedItem is not WorldRecord world || !CanSwitchWorld()) return;
        var dialog = new SaveFileDialog
        {
            Filter = "VoxelForge world archive (*.zip)|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            FileName = SafeFileName(world.Name) + ".zip"
        };
        if (dialog.ShowDialog(this) != true) return;
        using IDisposable? gate = TryBeginWorldSwitch();
        if (gate is null || !_worlds.Contains(world)) return;
        await ExportWorldAsync(world, dialog.FileName);
    }

    /// <summary>The caller holds the gate.</summary>
    private async Task ExportWorldAsync(WorldRecord world, string destinationPath)
    {
        string temporary = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (world.Id == _activeWorldId)
            {
                // No autosave flush: it waits for a running Generate, and the snapshot is all the ZIP needs.
                DrainEdits();
                await SaveActiveWorldSnapshotAsync();
            }
            string worldFile = WorldFilePath(world.Id);
            if (!File.Exists(worldFile)) throw new FileNotFoundException("The world data file is missing.");

            world.UpdatedUtc = DateTime.UtcNow;
            SaveWorldMetadata(world);
            await Task.Run(() =>
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
                {
                    archive.CreateEntryFromFile(worldFile, "world.vxf", CompressionLevel.NoCompression);
                    var metadataEntry = archive.CreateEntry("world.json", CompressionLevel.Optimal);
                    using var entryStream = metadataEntry.Open();
                    JsonSerializer.Serialize(entryStream, world, JsonOptions);
                }
                File.Move(temporary, destinationPath, true);
            });
            ShowStatus("Exported");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            System.Diagnostics.Trace.WriteLine($"Export failed: {ex}");
            ShowStatus("Export failed");
        }
    }

    private async void ImportWorldZip_Click(object sender, RoutedEventArgs e)
    {
        if (!CanSwitchWorld()) return;
        var dialog = new OpenFileDialog { Filter = "VoxelForge world archive (*.zip)|*.zip|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        using IDisposable? gate = TryBeginWorldSwitch();
        if (gate is null) return;

        string sourceZipPath = dialog.FileName;
        string temporaryWorld = Path.Combine(Path.GetTempPath(), "voxelforge-import-" + Guid.NewGuid().ToString("N") + ".vxf");
        // A close waits, so the process cannot end while the temporary copy or a half-made world exists.
        bool closeHeld = false;
        void HoldClose(object? _, System.ComponentModel.CancelEventArgs e) => e.Cancel = closeHeld = true;
        Closing += HoldClose;
        // A virus scanner can hold a new file for a moment.
        static void DeleteNew(Action delete)
        {
            for (int tries = 0; tries < 50; tries++)
                try { delete(); return; } catch { Thread.Sleep(20); }
        }
        try
        {
            string importedName = Path.GetFileNameWithoutExtension(sourceZipPath);
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(sourceZipPath);
                ZipArchiveEntry entry = archive.GetEntry("world.vxf")
                    ?? throw new InvalidDataException("The ZIP does not contain world.vxf.");
                if (entry.Length <= 0 || entry.Length > MaximumWorldArchiveBytes)
                    throw new InvalidDataException("The world archive has an invalid or excessive data size.");
                using Stream input = entry.Open();
                using var output = new FileStream(temporaryWorld, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            });
            if (_exitPersistenceDisabled) return;

            ProjectDto importedProject = await Task.Run(() => ReadProjectFile(temporaryWorld));
            if ((importedProject.Blocks?.Count ?? 0) > WorldLimits.MaxLoadBlocks || (importedProject.SmallBlocks?.Count ?? 0) > WorldLimits.MaxLoadSingleMicro)
                throw new InvalidDataException("The imported world contains too many blocks or microvoxels.");
            try
            {
                using var archive = ZipFile.OpenRead(sourceZipPath);
                ZipArchiveEntry? metadataEntry = archive.GetEntry("world.json");
                if (metadataEntry is not null && metadataEntry.Length <= 1024 * 1024)
                {
                    using var stream = metadataEntry.Open();
                    var imported = JsonSerializer.Deserialize<WorldRecord>(stream, JsonOptions);
                    if (!string.IsNullOrWhiteSpace(imported?.Name)) importedName = imported.Name;
                }
            }
            catch { }

            var world = new WorldRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = importedName.Trim().Length > 64 ? importedName.Trim()[..64] : importedName.Trim(),
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };
            string worldFolder = WorldFolder(world.Id);
            string destination = WorldFilePath(world.Id);
            if (_exitPersistenceDisabled) return;
            Directory.CreateDirectory(worldFolder);
            await Task.Run(() => File.Copy(temporaryWorld, destination, overwrite: true));
            if (_exitPersistenceDisabled)
            {
                DeleteNew(() => Directory.Delete(worldFolder, recursive: true));
                return;
            }

            SaveWorldMetadata(world);
            Closing -= HoldClose;
            _worlds.Add(world);
            FilterWorlds();
            WorldsListBox.SelectedItem = world;
            if (await LoadWorldAsync(world)) ShowStatus("Imported");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Import failed: {ex}");
            ShowStatus("Import failed");
        }
        finally
        {
            DeleteNew(() => File.Delete(temporaryWorld));
            Closing -= HoldClose;
            if (closeHeld) CloseLater();
        }
    }

    private sealed class WorldRecord
    {
        public WorldRecord() { }
        public string Id { get; set; } = "";
        public string Name { get; set; } = "World";
        public DateTime CreatedUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }
}
