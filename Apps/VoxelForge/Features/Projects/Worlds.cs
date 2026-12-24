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

    private string? PromptForWorldName(string title, string initialName)
    {
        var dialog = new Window
        {
            Title = title,
            Owner = this,
            Width = 340,
            Height = 155,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            Background = System.Windows.Media.Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = "World name", Margin = new Thickness(0, 0, 0, 5) });
        var nameBox = new TextBox { Text = initialName, MinHeight = 30 };
        panel.Children.Add(nameBox);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 76, Margin = new Thickness(0, 0, 6, 0) };
        cancel.Click += (_, _) => dialog.DialogResult = false;
        var create = new Button { Content = "OK", MinWidth = 76, IsDefault = true };
        create.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(nameBox.Text)) dialog.DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(create);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { nameBox.Focus(); nameBox.SelectAll(); };
        return dialog.ShowDialog() == true ? nameBox.Text.Trim() : null;
    }

    private async void CreateWorld_Click(object sender, RoutedEventArgs e)
    {
        string? name = PromptForWorldName("Create world", $"World {_worlds.Count + 1}");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Length > 64 ? name[..64] : name;
        try
        {
            await FlushAutosaveAsync();
            await SaveActiveWorldSnapshotAsync();
            SaveSessionState();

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
            ShowStatus($"Created world: {world.Name}.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not create world: {ex.Message}");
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
            ShowStatus($"Renamed world to {world.Name}.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not rename world: {ex.Message}");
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
            ShowStatus($"Could not load world: {ex.Message}");
        }
    }

    private async Task LoadWorldAsync(WorldRecord world)
    {
        if (world.Id == _activeWorldId) return;

        await FlushAutosaveAsync();
        await SaveActiveWorldSnapshotAsync();

        PauseSessionSaving();
        _activeWorldId = world.Id;
        _legacyWorldMigrationPending = false;
        _autosaveChunkFiles = null;
        _autosaveDirty = false;
        _autosaveRevision++;
        SaveUserSettingsNow();

        _loadingProject = true;
        try
        {
            ProjectDto project = await ReadLatestWorldStateAsync()
                ?? new ProjectDto { Blocks = [], SmallBlocks = [] };
            ApplyProjectDto(project);
        }
        finally { _loadingProject = false; }
        ResumeSessionSaving();
        if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
        ExportNameBox.Text = world.Name;
        world.UpdatedUtc = DateTime.UtcNow;
        SaveWorldMetadata(world);
        SaveUserSettingsNow();
        FilterWorlds();
        WorldsListBox.SelectedItem = world;
        ShowStatus($"Loaded {world.Name} ({_voxels.Count:N0} blocks).");
    }

    private async void DeleteWorld_Click(object sender, RoutedEventArgs e)
    {
        if (WorldsListBox.SelectedItem is not WorldRecord world) return;
        if (_worlds.Count <= 1)
        {
            ShowStatus("At least one world must remain.");
            return;
        }
        if (MessageBox.Show(this, $"Permanently delete '{world.Name}'?", "Delete world",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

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
            ShowStatus($"Deleted world: {world.Name}.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not delete world: {ex.Message}");
        }
    }

    private async Task SaveActiveWorldSnapshotAsync(
        RleVoxelWorld.Snapshot? preparedSnapshot = null,
        ProjectDto? preparedMetadata = null)
    {
        if (_isBuildingCustomBlock || string.IsNullOrWhiteSpace(_activeWorldId)) return;
        long snapshotStarted = Stopwatch.GetTimestamp();
        bool capturedHere = preparedSnapshot is null || preparedMetadata is null;
        RleVoxelWorld.Snapshot snapshot = preparedSnapshot ?? _voxels.CaptureSnapshot();
        ProjectDto metadata = preparedMetadata ?? CreateProjectDto(includeBlocks: false);
        // Shutdown supplies one immutable snapshot/metadata pair to both persistence
        // formats. Other callers still capture their own pair here.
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

    private void SaveActiveWorldSnapshotOnShutdown()
    {
        if (_isBuildingCustomBlock || string.IsNullOrWhiteSpace(_activeWorldId)) return;
        string destination = WorldFilePath(_activeWorldId);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var snapshot = _voxels.CaptureSnapshot();
            var metadata = CreateProjectDto(includeBlocks: false);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                WriteBinaryProject(stream, metadata, snapshot);
            File.Move(temporary, destination, true);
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
            ShowStatus($"Exported {world.Name} as a world ZIP.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            ShowStatus($"World export failed: {ex.Message}");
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
            if ((importedProject.Blocks?.Count ?? 0) > 2_000_000 || (importedProject.SmallBlocks?.Count ?? 0) > 500_000)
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
            ShowStatus($"Imported and loaded world: {world.Name}.");
        }
        catch (Exception ex)
        {
            ShowStatus($"World import failed: {ex.Message}");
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
