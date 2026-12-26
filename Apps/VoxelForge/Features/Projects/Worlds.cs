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
    private string AutosaveChunksFolder => Path.Combine(ActiveWorldFolder, "AutosaveChunks");
    private string AutosaveManifestPath => Path.Combine(ActiveWorldFolder, "autosave.manifest.json");

    private string WorldFolder(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException("The world identifier is invalid.");
        return Path.Combine(WorldsFolder, id);
    }

    private string WorldFilePath(string id) => Path.Combine(WorldFolder(id), "world.vxf");
    private string WorldMetadataPath(string id) => Path.Combine(WorldFolder(id), "world.json");

    private void InitializeWorldLibrary()
    {
        Directory.CreateDirectory(WorldsFolder);
        _worlds.Clear();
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
                _worlds.Add(record);
            }
            catch { }
        }

        if (_worlds.Count == 0)
        {
            _legacyWorldMigrationPending = true;
            File.WriteAllText(LegacyMigrationMarkerPath, "pending");
            var firstWorld = new WorldRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "My World",
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };
            _worlds.Add(firstWorld);
            SaveWorldMetadata(firstWorld);
        }
        else
        {
            _legacyWorldMigrationPending = File.Exists(LegacyMigrationMarkerPath);
        }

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
        string? name = PromptForWorldName("Create world", $"World {_worlds.Count + 1}");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Length > 64 ? name[..64] : name;
        try
        {
            await FlushAutosaveAsync();
            await SaveActiveWorldSnapshotAsync();

            var world = new WorldRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };
            SaveWorldMetadata(world);
            _worlds.Add(world);
            _activeWorldId = world.Id;
            _legacyWorldMigrationPending = false;
            _autosaveChunkFiles = null;
            _autosaveDirty = false;
            _autosaveRevision++;
            ApplyProjectDto(new ProjectDto { Blocks = [], SmallBlocks = [] });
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
        if (WorldsListBox.SelectedItem is not WorldRecord world) return;
        string? name = PromptForWorldName("Rename world", world.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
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

    private async Task LoadWorldAsync(WorldRecord world)
    {
        if (world.Id == _activeWorldId) return;

        await FlushAutosaveAsync();
        await SaveActiveWorldSnapshotAsync();

        string previous = _activeWorldId;
        try
        {
            await ReadAndApplyWorldAsync(world.Id);
        }
        catch
        {
            // The unreadable world stays as it is on disk; show the previous one again.
            await ReadAndApplyWorldAsync(previous);
            throw;
        }
        SaveUserSettingsNow();
        ExportNameBox.Text = world.Name;
        world.UpdatedUtc = DateTime.UtcNow;
        SaveWorldMetadata(world);
        SaveUserSettingsNow();
        FilterWorlds();
        WorldsListBox.SelectedItem = world;
        if (_loadSkipped == 0 && !_worldReadFailed) ShowStatus("Loaded");
    }

    /// <summary>Makes a world active. Throws, leaving its files alone, when it cannot be read.</summary>
    private async Task ReadAndApplyWorldAsync(string id)
    {
        _activeWorldId = id;
        _legacyWorldMigrationPending = false;
        _autosaveChunkFiles = null;
        _autosaveDirty = false;
        _autosaveRevision++;

        _loadingProject = true;
        try
        {
            ProjectDto? project = await ReadLatestWorldStateAsync();
            if (project is null && _worldReadFailed) throw new InvalidDataException("Unreadable world.");
            if (_worldReadFailed) BackUpActiveWorld();
            ApplyProjectDto(project ?? new ProjectDto { Blocks = [], SmallBlocks = [] });
            // No await up to here, so the queued autosave cannot have written yet.
            if (_loadSkipped > 0) BackUpActiveWorld();
            else if (!_worldReadFailed) UnblockSaving();
        }
        finally { _loadingProject = false; }
        if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
    }

    private async void DeleteWorld_Click(object sender, RoutedEventArgs e)
    {
        if (WorldsListBox.SelectedItem is not WorldRecord world) return;
        if (_worlds.Count <= 1)
        {
            ShowStatus("Keep one world");
            return;
        }
        if (!TouchDialog.Confirm(this, UiScale, $"Delete {world.Name}?")) return;

        try
        {
            if (world.Id == _activeWorldId)
            {
                WorldRecord replacement = _worlds.First(item => item.Id != world.Id);
                await LoadWorldAsync(replacement);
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

    private async Task SaveActiveWorldSnapshotAsync(
        RleVoxelWorld.Snapshot? preparedSnapshot = null,
        ProjectDto? preparedMetadata = null)
    {
        if (_exitPersistenceDisabled || _isBuildingCustomBlock || string.IsNullOrWhiteSpace(_activeWorldId) || SavingBlocked)
            return;
        long snapshotStarted = Stopwatch.GetTimestamp();
        bool capturedHere = preparedSnapshot is null || preparedMetadata is null;
        RleVoxelWorld.Snapshot snapshot = preparedSnapshot ?? _voxels.CaptureSnapshot();
        ProjectDto metadata = preparedMetadata ?? CreateProjectDto(includeBlocks: false);
        // World switching and export supply an immutable snapshot/metadata pair.
        // Ordinary autosaves use the incremental chunk manifest instead.
        if (capturedHere)
            _performancePhases.RecordAutosaveSnapshotPreparation(Stopwatch.GetElapsedTime(snapshotStarted).TotalMilliseconds);
        string destination = WorldFilePath(_activeWorldId);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Task.Run(() =>
            {
                long writeStarted = Stopwatch.GetTimestamp();
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    WriteBinaryProject(stream, metadata, snapshot);
                File.Move(temporary, destination, true);
                _performancePhases.RecordAutosaveBackgroundWrite(Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds);
            });
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private async void ExportWorldZip_Click(object sender, RoutedEventArgs e)
    {
        if (WorldsListBox.SelectedItem is not WorldRecord world) return;
        var dialog = new SaveFileDialog
        {
            Filter = "VoxelForge world archive (*.zip)|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            FileName = SafeFileName(world.Name) + ".zip"
        };
        if (dialog.ShowDialog(this) != true) return;

        string destinationPath = dialog.FileName;
        string temporary = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (world.Id == _activeWorldId)
                await SaveActiveWorldSnapshotAsync();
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
        var dialog = new OpenFileDialog { Filter = "VoxelForge world archive (*.zip)|*.zip|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;

        string sourceZipPath = dialog.FileName;
        string temporaryWorld = Path.Combine(Path.GetTempPath(), "voxelforge-import-" + Guid.NewGuid().ToString("N") + ".vxf");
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
            Directory.CreateDirectory(worldFolder);
            await Task.Run(() => File.Copy(temporaryWorld, destination, overwrite: true));
            File.Delete(temporaryWorld);

            SaveWorldMetadata(world);
            _worlds.Add(world);
            FilterWorlds();
            WorldsListBox.SelectedItem = world;
            await LoadWorldAsync(world);
            ShowStatus("Imported");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Import failed: {ex}");
            ShowStatus("Import failed");
        }
        finally
        {
            try { if (File.Exists(temporaryWorld)) File.Delete(temporaryWorld); } catch { }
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
