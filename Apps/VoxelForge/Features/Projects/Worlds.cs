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
        try
        {
            SaveProjectToAutosave();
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
            ShowStatus($"Created world: {world.Name}.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not create world: {ex.Message}");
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

        SaveProjectToAutosave();
        await SaveActiveWorldSnapshotAsync();

        _activeWorldId = world.Id;
        _legacyWorldMigrationPending = false;
        _autosaveChunkFiles = null;
        _autosaveDirty = false;
        _autosaveRevision++;
        SaveUserSettingsNow();

        ProjectDto? project = await ReadAutosaveAsync();
        if (project is null)
        {
            string worldFile = WorldFilePath(world.Id);
            project = File.Exists(worldFile)
                ? await Task.Run(() => ReadProjectFile(worldFile))
                : new ProjectDto { Blocks = [], SmallBlocks = [] };
        }

        ApplyProjectDto(project);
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

    private async Task SaveActiveWorldSnapshotAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeWorldId)) return;
        RleVoxelWorld.Snapshot snapshot = _voxels.CaptureSnapshot();
        ProjectDto metadata = CreateProjectDto(includeBlocks: false);
        string destination = WorldFilePath(_activeWorldId);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                WriteBinaryProject(stream, metadata, snapshot);
            File.Move(temporary, destination, true);
        });
    }

    private void SaveActiveWorldSnapshotOnShutdown()
    {
        if (string.IsNullOrWhiteSpace(_activeWorldId)) return;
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
            {
                SaveProjectToAutosave();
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
                    archive.CreateEntryFromFile(worldFile, "world.vxf", CompressionLevel.Optimal);
                    string manifestPath = Path.Combine(WorldFolder(world.Id), "autosave.manifest.json");
                    if (File.Exists(manifestPath))
                    {
                        archive.CreateEntryFromFile(manifestPath, "autosave.manifest.json", CompressionLevel.Optimal);
                        var manifest = JsonSerializer.Deserialize<AutosaveManifest>(File.ReadAllText(manifestPath), JsonOptions);
                        if (manifest?.ChunkFiles is not null)
                        {
                            foreach (string fileName in manifest.ChunkFiles.Values.Distinct(StringComparer.Ordinal))
                            {
                                if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName)
                                    throw new InvalidDataException("The world autosave contains an invalid chunk filename.");
                                string chunkPath = Path.Combine(WorldFolder(world.Id), "AutosaveChunks", fileName);
                                if (!File.Exists(chunkPath))
                                    throw new InvalidDataException("A referenced world autosave chunk is missing.");
                                archive.CreateEntryFromFile(chunkPath, "AutosaveChunks/" + fileName, CompressionLevel.Optimal);
                            }
                        }
                    }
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

            _ = await Task.Run(() => ReadProjectFile(temporaryWorld));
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
                Name = importedName.Trim(),
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };
            string worldFolder = WorldFolder(world.Id);
            Directory.CreateDirectory(worldFolder);
            File.Move(temporaryWorld, WorldFilePath(world.Id), true);

            using (var archive = ZipFile.OpenRead(sourceZipPath))
            {
                ZipArchiveEntry? manifestEntry = archive.GetEntry("autosave.manifest.json");
                if (manifestEntry is not null)
                {
                    if (manifestEntry.Length <= 0 || manifestEntry.Length > 16 * 1024 * 1024)
                        throw new InvalidDataException("The world autosave manifest is invalid.");
                    string manifestPath = Path.Combine(worldFolder, "autosave.manifest.json");
                    using (Stream input = manifestEntry.Open())
                    using (var output = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        input.CopyTo(output);

                    var manifest = JsonSerializer.Deserialize<AutosaveManifest>(File.ReadAllText(manifestPath), JsonOptions)
                        ?? throw new InvalidDataException("The world autosave manifest could not be read.");
                    if (manifest.ChunkFiles is null || manifest.Metadata is null)
                        throw new InvalidDataException("The world autosave manifest is incomplete.");

                    string chunksFolder = Path.Combine(worldFolder, "AutosaveChunks");
                    Directory.CreateDirectory(chunksFolder);
                    foreach (string fileName in manifest.ChunkFiles.Values.Distinct(StringComparer.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName)
                            throw new InvalidDataException("The world autosave contains an invalid chunk filename.");
                        ZipArchiveEntry chunkEntry = archive.GetEntry("AutosaveChunks/" + fileName)
                            ?? throw new InvalidDataException("A world autosave chunk is missing from the ZIP.");
                        if (chunkEntry.Length <= 0 || chunkEntry.Length > 16 * 1024 * 1024)
                            throw new InvalidDataException("A world autosave chunk has an invalid size.");
                        using Stream input = chunkEntry.Open();
                        using var output = new FileStream(Path.Combine(chunksFolder, fileName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        input.CopyTo(output);
                    }
                }
            }
            SaveWorldMetadata(world);
            _worlds.Add(world);
            FilterWorlds();
            WorldsListBox.SelectedItem = world;
            ShowStatus($"Imported world: {world.Name}. Select it and choose Load World to open it.");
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
