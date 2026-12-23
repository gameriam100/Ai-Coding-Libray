using Microsoft.Win32;
using System.Diagnostics;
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
    private async void SaveStructure_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionA is null || _selectionB is null) { ShowStatus("Pick both selection corners before saving."); return; }
        var a = _selectionA.Value; var b = _selectionB.Value;
        int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        int minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        int sizeX = maxX - minX + 1, sizeY = maxY - minY + 1, sizeZ = maxZ - minZ + 1;
        long volume = (long)sizeX * sizeY * sizeZ;
        if (volume > 6_000_000)
        {
            ShowStatus("That selection is too large to store safely. Reduce its size.");
            return;
        }

        var record = new StructureRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(StructureNameBox.Text) ? $"Structure {_structures.Count + 1}" : StructureNameBox.Text.Trim()[..Math.Min(40, StructureNameBox.Text.Trim().Length)],
            Size = [sizeX, sizeY, sizeZ],
            SavedAt = DateTime.UtcNow
        };
        // Clone the RLE world once on the UI thread. Selection expansion, JSON
        // serialization and disk I/O operate only on that immutable snapshot.
        var snapshot = _voxels.CaptureSnapshot();

        SaveStructureButton.IsEnabled = false;
        try
        {
            Directory.CreateDirectory(StructuresFolder);
            record.FilePath = Path.Combine(StructuresFolder, SafeFileName(record.Name) + "-" + record.Id[..8] + ".json");
            string outputPath = record.FilePath;
            ShowStatus($"Saving {record.Name}...");
            bool saved = await Task.Run(() =>
            {
                var palette = new List<string> { "" };
                var paletteIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [""] = 0 };
                var runs = new List<StructureRun>();
                long cursor = 0;
                int blockCount = 0;

                void AppendRun(int paletteIndex, long length)
                {
                    if (length <= 0) return;
                    long remaining = length;
                    if (runs.Count > 0 && runs[^1].PaletteIndex == paletteIndex)
                    {
                        int merge = (int)Math.Min(int.MaxValue - (long)runs[^1].Length, remaining);
                        runs[^1].Length += merge;
                        remaining -= merge;
                    }
                    while (remaining > 0)
                    {
                        int part = (int)Math.Min(int.MaxValue, remaining);
                        runs.Add(new StructureRun { PaletteIndex = paletteIndex, Length = part });
                        remaining -= part;
                    }
                }

                var spans = snapshot.EnumerateSpans()
                    .Where(span => span.X >= minX && span.X <= maxX && span.Z >= minZ && span.Z <= maxZ)
                    .Select(span =>
                    {
                        int startY = Math.Max(span.StartY, minY);
                        int endY = Math.Min(checked(span.StartY + span.Length), maxY + 1);
                        long startIndex = ((long)(span.X - minX) * sizeZ + (span.Z - minZ)) * sizeY + (startY - minY);
                        return (Span: span, StartY: startY, EndY: endY, StartIndex: startIndex);
                    })
                    .Where(item => item.EndY > item.StartY)
                    .OrderBy(item => item.StartIndex);

                foreach (var item in spans)
                {
                    if (item.StartIndex < cursor)
                        throw new InvalidDataException("The voxel snapshot contains overlapping structure spans.");
                    AppendRun(0, item.StartIndex - cursor);
                    if (!paletteIndices.TryGetValue(item.Span.BlockId, out int paletteIndex))
                    {
                        paletteIndex = palette.Count;
                        paletteIndices.Add(item.Span.BlockId, paletteIndex);
                        palette.Add(item.Span.BlockId);
                    }
                    int length = item.EndY - item.StartY;
                    AppendRun(paletteIndex, length);
                    blockCount = checked(blockCount + length);
                    cursor = item.StartIndex + length;
                }

                AppendRun(0, volume - cursor);
                if (blockCount == 0) return false;
                record.Palette = palette;
                record.Runs = runs;
                record.Blocks = null;
                record.BlockCount = blockCount;
                string temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporaryPath, JsonSerializer.Serialize(record, JsonOptions));
                    File.Move(temporaryPath, outputPath, true);
                    return true;
                }
                finally { try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { } }
            });

            if (!saved)
            {
                ShowStatus("The selected area is empty.");
                return;
            }
            LoadStructures();
            ShowStatus($"Saved {record.Name} ({sizeX} × {sizeY} × {sizeZ}) · {record.BlockCount:N0} blocks.");
        }
        catch (Exception ex) { ShowStatus($"Could not save structure: {ex.Message}"); }
        finally { SaveStructureButton.IsEnabled = true; }
    }

    private void LoadStructures()
    {
        _structures.Clear();
        try
        {
            Directory.CreateDirectory(StructuresFolder);
            var loaded = new List<StructureRecord>();
            foreach (string file in Directory.GetFiles(StructuresFolder, "*.json"))
            {
                try
                {
                    var record = JsonSerializer.Deserialize<StructureRecord>(File.ReadAllText(file), JsonOptions);
                    if (record is null || record.Size is null || record.Size.Length != 3) continue;
                    record.Name = string.IsNullOrWhiteSpace(record.Name) ? "Structure" : record.Name.Trim();
                    if (string.IsNullOrWhiteSpace(record.Id) || record.Id.Length < 8) record.Id = Guid.NewGuid().ToString("N");
                    int sx = record.Size[0], sy = record.Size[1], sz = record.Size[2];
                    long volume = (long)sx * sy * sz;
                    if (sx < 1 || sy < 1 || sz < 1 || sx > 4096 || sy > WorldHeight || sz > 4096 || volume > 6_000_000) continue;

                    bool migratedLegacy = record.Blocks is not null;
                    if (migratedLegacy)
                    {
                        if (record.Blocks!.Count != volume) continue;
                        var palette = new List<string> { "" };
                        var paletteIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [""] = 0 };
                        var runs = new List<StructureRun>();
                        int lastPalette = -1;
                        int runLength = 0;
                        int blockCount = 0;
                        void FlushLegacyRun()
                        {
                            if (runLength > 0) runs.Add(new StructureRun { PaletteIndex = lastPalette, Length = runLength });
                        }
                        for (int x = 0; x < sx; x++)
                        for (int z = 0; z < sz; z++)
                        for (int y = 0; y < sy; y++)
                        {
                            string? id = record.Blocks![(y * sz + z) * sx + x];
                            int paletteIndex = 0;
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                if (!paletteIndices.TryGetValue(id, out paletteIndex))
                                {
                                    paletteIndex = palette.Count;
                                    paletteIndices.Add(id, paletteIndex);
                                    palette.Add(id);
                                }
                                blockCount++;
                            }
                            if (paletteIndex != lastPalette)
                            {
                                FlushLegacyRun();
                                lastPalette = paletteIndex;
                                runLength = 0;
                            }
                            runLength++;
                        }
                        FlushLegacyRun();
                        record.Palette = palette;
                        record.Runs = runs;
                        record.Blocks = null;
                        record.BlockCount = blockCount;
                        record.NeedsMigration = true;
                    }
                    else
                    {
                        if (record.Palette is null || record.Palette.Count == 0 || record.Palette.Count > 65536 ||
                            !string.IsNullOrEmpty(record.Palette[0]) || record.Palette.Skip(1).Any(string.IsNullOrWhiteSpace) ||
                            record.Runs is null || record.Runs.Count == 0 || record.Runs.Count > 6_000_000) continue;
                        long totalRunLength = 0;
                        int occupiedCount = 0;
                        bool validRuns = true;
                        foreach (StructureRun run in record.Runs)
                        {
                            if (run is null || run.Length <= 0 || run.PaletteIndex < 0 || run.PaletteIndex >= record.Palette.Count)
                            { validRuns = false; break; }
                            totalRunLength += run.Length;
                            if (totalRunLength > volume) { validRuns = false; break; }
                            if (run.PaletteIndex != 0) occupiedCount = checked(occupiedCount + run.Length);
                        }
                        if (!validRuns || totalRunLength != volume) continue;
                        record.BlockCount = occupiedCount;
                    }
                    record.FilePath = file;
                    loaded.Add(record);
                }
                catch { }
            }

            foreach (var record in loaded.OrderByDescending(item => item.SavedAt).Take(50)) _structures.Add(record);
            foreach (StructureRecord record in _structures.Where(item => item.NeedsMigration))
            {
                record.NeedsMigration = false;
                string migratedJson = JsonSerializer.Serialize(record, JsonOptions);
                string migratedPath = record.FilePath!;
                _ = Task.Run(() =>
                {
                    string temporaryPath = migratedPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try { File.WriteAllText(temporaryPath, migratedJson); File.Move(temporaryPath, migratedPath, true); }
                    catch { try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { } }
                });
            }
            var retained = _structures.Select(item => item.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var record in loaded.Where(item => !retained.Contains(item.FilePath)))
                if (record.FilePath is not null && File.Exists(record.FilePath)) File.Delete(record.FilePath);
        }
        catch { }
        FilterStructures();
    }

    private void StructureSearch_TextChanged(object sender, TextChangedEventArgs e) => FilterStructures();

    private void FilterStructures()
    {
        string query = StructureSearchBox?.Text?.Trim() ?? "";
        StructuresListBox.ItemsSource = string.IsNullOrWhiteSpace(query)
            ? _structures
            : _structures.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void LoadStructure_Click(object sender, RoutedEventArgs e)
    {
        if (StructuresListBox.SelectedItem is not StructureRecord record) return;
        if (record.BlockCount == 0 || record.Runs is null || record.Palette is null)
        { ShowStatus("This structure contains no blocks."); return; }
        PushUndo();
        _collisionOccupancy.Clear();
        _smallVoxels.Clear();
        var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
        var loadedBlocks = new List<KeyValuePair<Cell, BlockDefinition>>(record.BlockCount);
        long cursor = 0;
        int sizeX = record.Size[0], sizeY = record.Size[1], sizeZ = record.Size[2];
        foreach (StructureRun run in record.Runs)
        {
            if (run.PaletteIndex != 0 && run.PaletteIndex < record.Palette.Count &&
                blocksById.TryGetValue(record.Palette[run.PaletteIndex], out BlockDefinition? block))
            {
                for (int offset = 0; offset < run.Length; offset++)
                {
                    long linear = cursor + offset;
                    int y = (int)(linear % sizeY);
                    int z = (int)(linear / sizeY % sizeZ);
                    int x = (int)(linear / ((long)sizeY * sizeZ));
                    var cell = new Cell(x, y, z);
                    if (InBounds(cell))
                        loadedBlocks.Add(new KeyValuePair<Cell, BlockDefinition>(cell, block));
                }
            }
            cursor += run.Length;
        }
        _voxels.ReplaceAll(loadedBlocks);
        RebuildWorldVisuals(); ScheduleAutosave(); ShowStatus($"Replaced the build with {record.Name}.");
    }

    private void DeleteStructure_Click(object sender, RoutedEventArgs e)
    {
        if (StructuresListBox.SelectedItem is not StructureRecord record) return;
        if (record.FilePath is not null && File.Exists(record.FilePath)) File.Delete(record.FilePath);
        LoadStructures();
        ShowStatus($"Deleted structure: {record.Name}.");
    }

    private void SaveWaypoint_Click(object sender, RoutedEventArgs e)
    {
        string name = string.IsNullOrWhiteSpace(WaypointNameBox.Text) ? $"View {_waypoints.Count + 1}" : WaypointNameBox.Text.Trim();
        var current = _isInteractive ? _cameraEye : GetOrbitCameraPosition();
        _waypoints.Add(new WaypointRecord { Name = name, X = current.X, Y = current.Y, Z = current.Z, Yaw = _yaw, Pitch = _pitch, Distance = _distance });
        PersistWaypoints();
        ShowStatus($"Saved viewpoint: {name}.");
    }

    private Point3D GetOrbitCameraPosition()
    {
        double cp = Math.Cos(_pitch);
        return new Point3D(_focus.X + _distance * Math.Sin(_yaw) * cp, _focus.Y + _distance * Math.Sin(_pitch), _focus.Z + _distance * Math.Cos(_yaw) * cp);
    }

    private void GoWaypoint_Click(object sender, RoutedEventArgs e)
    {
        if (WaypointsListBox.SelectedItem is not WaypointRecord waypoint) return;
        _cameraEye = new Point3D(waypoint.X, waypoint.Y, waypoint.Z);
        ClampCameraToWorld();
        _hasInteractiveCameraPose = true;
        _yaw = waypoint.Yaw;
        _pitch = Math.Clamp(waypoint.Pitch, -1.48, 1.48);
        _distance = Math.Clamp(waypoint.Distance, 3.5, 500);
        if (!_isInteractive)
        {
            double cp = Math.Cos(_pitch);
            _focus = new Point3D(
                waypoint.X - _distance * Math.Sin(_yaw) * cp,
                waypoint.Y - _distance * Math.Sin(_pitch),
                waypoint.Z - _distance * Math.Cos(_yaw) * cp);
        }
        UpdateCamera();
        ShowStatus($"Moved to {waypoint.Name}.");
    }

    private void GoHome_Click(object sender, RoutedEventArgs e) => ResetCamera();

    private void DeleteWaypoint_Click(object sender, RoutedEventArgs e)
    {
        if (WaypointsListBox.SelectedItem is not WaypointRecord waypoint) return;
        _waypoints.Remove(waypoint); PersistWaypoints();
    }

    private void LoadWaypoints()
    {
        try
        {
            if (File.Exists(WaypointsPath))
            {
                var records = JsonSerializer.Deserialize<List<WaypointRecord>>(File.ReadAllText(WaypointsPath), JsonOptions);
                if (records is not null)
                {
                    foreach (var item in records.Take(100))
                    {
                        if (item is null) continue;
                        if (!double.IsFinite(item.X) || !double.IsFinite(item.Y) || !double.IsFinite(item.Z)) continue;
                        item.Name = string.IsNullOrWhiteSpace(item.Name) ? "Waypoint" : item.Name.Trim();
                        item.X = Math.Clamp(item.X, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);
                        item.Y = Math.Clamp(item.Y, 0, WorldHeight + 10);
                        item.Z = Math.Clamp(item.Z, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);
                        item.Yaw = double.IsFinite(item.Yaw) ? item.Yaw : 0.78;
                        item.Pitch = double.IsFinite(item.Pitch) ? Math.Clamp(item.Pitch, -1.48, 1.48) : 0.48;
                        item.Distance = double.IsFinite(item.Distance) ? Math.Clamp(item.Distance, 3.5, 500) : 25;
                        _waypoints.Add(item);
                    }
                }
            }
        }
        catch { _waypoints.Clear(); }
    }

    private void PersistWaypoints()
    {
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(WaypointsPath, JsonSerializer.Serialize(_waypoints, JsonOptions));
        }
        catch (Exception ex) { ShowStatus($"Could not save viewpoints: {ex.Message}"); }
    }

    private async void SaveProject_Click(object sender, RoutedEventArgs e)
    {
        if (_isBuildingCustomBlock)
        {
            ShowStatus("Leave the 3D Block Maker before saving a project.");
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "VoxelForge binary project (*.vxf)|*.vxf",
            DefaultExt = ".vxf",
            AddExtension = true,
            FileName = SafeFileName(ExportNameBox.Text) + ".vxf"
        };
        if (dialog.ShowDialog(this) != true) return;

        string? temporaryPath = null;
        SaveProjectButton.IsEnabled = false;
        OpenProjectButton.IsEnabled = false;
        AutoSaveStatus.Text = "Saving project...";
        try
        {
            // CaptureSnapshot performs the one UI-thread clone. Compression and disk I/O
            // then run on a worker without touching the live world.
            long snapshotStarted = Stopwatch.GetTimestamp();
            var snapshot = _voxels.CaptureSnapshot();
            var metadata = CreateProjectDto(includeBlocks: false);
            // Measure the entire UI-thread preparation boundary, not just the RLE clone.
            _performancePhases.RecordAutosaveSnapshotPreparation(Stopwatch.GetElapsedTime(snapshotStarted).TotalMilliseconds);
            string destinationPath = dialog.FileName;
            temporaryPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string writePath = temporaryPath;

            await Task.Run(() =>
            {
                long writeStarted = Stopwatch.GetTimestamp();
                using (var stream = new FileStream(writePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    WriteBinaryProject(stream, metadata, snapshot);
                File.Move(writePath, destinationPath, true);
                _performancePhases.RecordAutosaveBackgroundWrite(Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds);
            });

            temporaryPath = null;
            _currentProjectPath = destinationPath;
            AutoSaveStatus.Text = "Project saved";
            ShowStatus("Project saved.");
        }
        catch (Exception ex)
        {
            AutoSaveStatus.Text = "Save failed";
            ShowStatus($"Save failed: {ex.Message}");
        }
        finally
        {
            SaveProjectButton.IsEnabled = true;
            OpenProjectButton.IsEnabled = true;
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (_isBuildingCustomBlock)
        {
            ShowStatus("Leave the 3D Block Maker before opening a project.");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Filter = "VoxelForge projects (*.vxf;*.json)|*.vxf;*.json|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;

        SaveProjectButton.IsEnabled = false;
        OpenProjectButton.IsEnabled = false;
        AutoSaveStatus.Text = "Loading project...";
        try
        {
            // Both binary decompression and legacy JSON parsing happen off the UI thread.
            var readMetrics = await Task.Run(() =>
            {
                long allocatedBytesBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                ProjectDto loadedDto = ReadProjectFile(dialog.FileName);
                return (
                    Dto: loadedDto,
                    Elapsed: Stopwatch.GetElapsedTime(startedAt),
                    AllocatedBytes: Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocatedBytesBefore));
            });
            ProjectDto dto = readMetrics.Dto;
            long projectFileBytes = new FileInfo(dialog.FileName).Length;
            long applyAllocatedBytesBefore = GC.GetAllocatedBytesForCurrentThread();
            long applyStartedAt = Stopwatch.GetTimestamp();
            ApplyProjectDto(dto);
            TimeSpan applyElapsed = Stopwatch.GetElapsedTime(applyStartedAt);
            long applyAllocatedBytes = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - applyAllocatedBytesBefore);
            _currentProjectPath = dialog.FileName;
            AutoSaveStatus.Text = "Project loaded";
            ShowStatus($"Opened project · file {projectFileBytes / (1024.0 * 1024.0):N1} MB · {dto.Blocks.Count:N0} blocks · {dto.SmallBlocks.Count:N0} microvoxels · {dto.BlockAttributes.Count:N0} attributes · {dto.CustomColorBlocks.Count + dto.CustomTextureBlocks.Count:N0} custom definitions · read {readMetrics.Elapsed.TotalMilliseconds:N0} ms / {readMetrics.AllocatedBytes / (1024.0 * 1024.0):N1} MB · apply {applyElapsed.TotalMilliseconds:N0} ms / {applyAllocatedBytes / (1024.0 * 1024.0):N1} MB.");
        }
        catch (Exception ex)
        {
            AutoSaveStatus.Text = "Open failed";
            ShowStatus($"Open failed: {ex.Message}");
        }
        finally
        {
            SaveProjectButton.IsEnabled = true;
            OpenProjectButton.IsEnabled = true;
        }
    }

    private ProjectDto CreateProjectDto(List<BlockDto>? blockSnapshot = null, bool includeBlocks = true)
    {
        return new ProjectDto
        {
            ChunkCount = 1,
            Blocks = blockSnapshot ?? (includeBlocks ? _voxels.Select(p => new BlockDto { X = p.Key.X, Y = p.Key.Y, Z = p.Key.Z, Id = p.Value.Id }).ToList() : []),
            SmallBlocks = _smallVoxels.Select(p => new SmallBlockDto { X = p.Key.X, Y = p.Key.Y, Z = p.Key.Z, Id = _materials.GetBlock(p.Value).Id }).ToList(),
            BlockAttributes = _blockAttributes.Select(p => new BlockAttributeDto { X = p.Key.X, Y = p.Key.Y, Z = p.Key.Z, LightEnabled = p.Value.LightEnabled, LightRange = p.Value.LightRange }).ToList(),
            ColorBlockTints = _blocks.Where(b => b.Category == "color" && !b.Id.StartsWith("custom_color_", StringComparison.OrdinalIgnoreCase)).Select(b => new ColorBlockTintDto { Id = b.Id, R = b.Color.R, G = b.Color.G, B = b.Color.B }).ToList(),
            CustomColorBlocks = _blocks.Where(b => b.Id.StartsWith("custom_color_", StringComparison.OrdinalIgnoreCase) && !b.IsDeleted).Select(b => new CustomColorBlockDto { Id = b.Id, SourceId = b.ColorSourceId, R = b.Color.R, G = b.Color.G, B = b.Color.B }).ToList(),
            CustomTextureBlocks = _blocks.Where(b => b.Category == "custom" && !b.IsDeleted).Select(b => new CustomTextureBlockDto
            {
                Id = b.Id, Name = b.Name,
                TopPixels = EncodeTexturePixels(b.TopTexture!),
                MiddlePixels = EncodeTexturePixels(b.SideTexture!),
                BottomPixels = EncodeTexturePixels(b.BottomTexture!),
                ShapeBits = EncodeCustomShapeBits(b.CustomShapeVoxels),
                ShapeMaterials = b.CustomShapeMaterials is null ? "" : Convert.ToBase64String(b.CustomShapeMaterials),
                ShapeColors = b.CustomShapeColorIds?.Select(id => id[^6..]).ToList() ?? []
            }).ToList(),
            SelectedBlockId = SelectedBlock.Id,
            BrushMode = _brushMode, DrawingPlane = _drawingPlane, BrushShape = _brushShape, BrushSize = _brushSize,
            BuildSpeed = _buildSpeed, PlaceSpeed = _placeSpeed, MirrorX = _mirrorX, MirrorY = _mirrorY,
            ConnectedBlocks = _connectedBlocks, SelectionA = _selectionA, SelectionB = _selectionB, SelectionVisible = _selectionVisible,
            MoveSpeed = _moveSpeed, MouseSensitivity = _mouseSensitivity, MouseSensitivityScaleVersion = 1, FieldOfView = _fieldOfView,
            BlockRange = _blockRange, InfiniteRange = _infiniteRange, NoClip = _noClip, TwoDMode = _twoDMode,
            PlaceSounds = _placeSounds, BreakSounds = _breakSounds, Particles = _particlesEnabled, EffectsVolume = _effectsVolume,
            CameraEye = new double[] { _cameraEye.X, _cameraEye.Y, _cameraEye.Z }, Yaw = _yaw, Pitch = _pitch,
            Favorites = _favoriteIds.ToList(), Recent = _recentIds.ToList(), ActiveTab = _activeTab,
            ExportName = ExportNameBox.Text
        };
    }

    private void ApplyProjectDto(ProjectDto dto)
    {
        dto.Blocks ??= [];
        dto.SmallBlocks ??= [];
        dto.BlockAttributes ??= [];
        dto.ColorBlockTints ??= [];
        dto.CustomColorBlocks ??= [];
        dto.CustomTextureBlocks ??= [];
        dto.CameraEye ??= [8, 5, 28];
        dto.Favorites ??= [];
        dto.Recent ??= [];
        if (dto.Blocks.Count > 2_000_000 || dto.SmallBlocks.Count > 500_000) throw new InvalidDataException("The project contains too many blocks.");
        _loadingProject = true;
        try
        {
            _collisionOccupancy.Clear();
            _smallVoxels.Clear();
            foreach (BlockDefinition customBlock in _blocks.Where(block => block.IsCustom))
                customBlock.IsDeleted = true;
            // Keep one case-insensitive lookup across custom-block restoration and
            // the rest of project application, including custom color source IDs.
            var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
            foreach (CustomColorBlockDto custom in dto.CustomColorBlocks.Take(4096))
            {
                if (string.IsNullOrWhiteSpace(custom.Id) || string.IsNullOrWhiteSpace(custom.SourceId)) continue;
                if (custom.SourceId == SolidColorSource)
                {
                    int previousBlockCount = _blocks.Count;
                    CreateSolidColorBlock(Color.FromRgb((byte)Math.Clamp(custom.R, 0, 255), (byte)Math.Clamp(custom.G, 0, 255), (byte)Math.Clamp(custom.B, 0, 255)));
                    for (int i = previousBlockCount; i < _blocks.Count; i++)
                        blocksById[_blocks[i].Id] = _blocks[i];
                    continue;
                }
                if (!blocksById.TryGetValue(custom.SourceId, out BlockDefinition? source) ||
                    source.Category != "color") continue;
                Color tint = Color.FromRgb((byte)Math.Clamp(custom.R, 0, 255), (byte)Math.Clamp(custom.G, 0, 255), (byte)Math.Clamp(custom.B, 0, 255));
                BlockDefinition restored = CreateCustomColorBlock(source, tint);
                if (!string.Equals(restored.Id, custom.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A custom color block has an inconsistent identifier.");
                blocksById[restored.Id] = restored;
            }
            foreach (CustomTextureBlockDto custom in dto.CustomTextureBlocks.Take(1024))
                RestoreCustomTextureBlock(custom);

            // Add custom texture definitions restored above to the existing lookup.
            foreach (BlockDefinition block in _blocks)
                blocksById[block.Id] = block;
            var loadedBlocks = new List<KeyValuePair<Cell, BlockDefinition>>(dto.Blocks.Count);
            foreach (var item in dto.Blocks)
            {
                if (item is null || !blocksById.TryGetValue(item.Id, out BlockDefinition? block)) continue;
                var cell = new Cell(item.X, item.Y, item.Z);
                if (InBounds(cell))
                    loadedBlocks.Add(new KeyValuePair<Cell, BlockDefinition>(cell, block));
            }
            _voxels.ReplaceAll(loadedBlocks);
            _blockAttributes.Clear();
            _attributeSelectedBlocks.Clear();
            _lightSourceCellsPendingRefresh.Clear();
            foreach (BlockAttributeDto item in dto.BlockAttributes.Take(2_000_000))
            {
                if (item is null || !item.LightEnabled) continue;
                var cell = new Cell(item.X, item.Y, item.Z);
                if (InBounds(cell) && _voxels.ContainsKey(cell))
                    _blockAttributes[cell] = new BlockAttributeState(true, Math.Clamp(item.LightRange, 1, 16));
            }
            // Resolve the runtime material ID once per distinct block type rather
            // than repeating the registry's string lookup for every microvoxel.
            var smallMaterialIds = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            foreach (SmallBlockDto item in dto.SmallBlocks)
            {
                if (item is null || !blocksById.TryGetValue(item.Id, out BlockDefinition? smallBlock)) continue;
                if (item.Y < 0 || item.Y >= WorldHeight * 16) continue;
                var baseCell = new Cell((int)Math.Floor(item.X / 16.0), (int)Math.Floor(item.Y / 16.0), (int)Math.Floor(item.Z / 16.0));
                if (!InBounds(baseCell)) continue;

                if (!smallMaterialIds.TryGetValue(item.Id, out ushort materialId))
                {
                    materialId = _materials.GetId(smallBlock);
                    smallMaterialIds.Add(item.Id, materialId);
                }
                _smallVoxels[new MicroCell(item.X, item.Y, item.Z)] = materialId;
            }
            foreach (BlockDefinition colorBlock in _blocks.Where(b => b.Category == "color" && !b.IsDeleted))
                ApplyColorBlockTint(colorBlock, Colors.White);
            foreach (ColorBlockTintDto tint in dto.ColorBlockTints.Take(32))
            {
                BlockDefinition? colorBlock = blocksById.TryGetValue(tint.Id, out BlockDefinition? tintCandidate) &&
                    tintCandidate.Category == "color" && !tintCandidate.IsDeleted ? tintCandidate : null;
                if (colorBlock is not null)
                    ApplyColorBlockTint(colorBlock, Color.FromRgb((byte)Math.Clamp(tint.R, 0, 255), (byte)Math.Clamp(tint.G, 0, 255), (byte)Math.Clamp(tint.B, 0, 255)));
            }
            foreach (CustomColorBlockDto custom in dto.CustomColorBlocks.Take(4096))
            {
                BlockDefinition? colorBlock = blocksById.TryGetValue(custom.Id, out BlockDefinition? customCandidate) &&
                    customCandidate.Category == "color" && !customCandidate.IsDeleted ? customCandidate : null;
                if (colorBlock is not null)
                    ApplyColorBlockTint(colorBlock, Color.FromRgb((byte)Math.Clamp(custom.R, 0, 255), (byte)Math.Clamp(custom.G, 0, 255), (byte)Math.Clamp(custom.B, 0, 255)));
            }
            _glAtlasRevision++;
            SelectedBlock = blocksById.TryGetValue(dto.SelectedBlockId, out BlockDefinition? selectedBlock)
                ? selectedBlock
                : FindBlock("grass_block");
            _brushMode = new[] { "Vanilla", "Drawing", "Paint" }.Contains(dto.BrushMode) ? dto.BrushMode : "Vanilla";
            _editorMode = _brushMode switch { "Drawing" => "Drawing", "Paint" => "Painting", _ => "Vanilla" };
            _drawingPlane = dto.DrawingPlane == "Wall" ? "Wall" : "Floor";
            _brushShape = dto.BrushShape;
            _brushSize = Math.Clamp(dto.BrushSize, 1, 16);
            _buildSpeed = dto.BuildSpeed; _placeSpeed = dto.PlaceSpeed;
            _mirrorX = dto.MirrorX; _mirrorY = dto.MirrorY; _connectedBlocks = dto.ConnectedBlocks;
            _selectionA = dto.SelectionA; _selectionB = dto.SelectionB; _selectionVisible = dto.SelectionVisible;
            _selectionPickMode = _selectionA is not null && _selectionB is not null ? 2 : 0;
            _moveSpeed = Math.Clamp(dto.MoveSpeed, 1, 10);
            _mouseSensitivity = dto.MouseSensitivityScaleVersion >= 1
                ? Math.Clamp(dto.MouseSensitivity, 0, 1)
                : Math.Clamp(dto.MouseSensitivity / 2.0, 0, 1);
            _fieldOfView = Math.Clamp(dto.FieldOfView, 50, 110); _blockRange = Math.Clamp(dto.BlockRange, 1, 64);
            _infiniteRange = dto.InfiniteRange; _noClip = dto.NoClip; _twoDMode = dto.TwoDMode; _smallBlocksMode = false;
            _placeSounds = dto.PlaceSounds; _breakSounds = dto.BreakSounds; _particlesEnabled = dto.Particles; _effectsVolume = Math.Clamp(dto.EffectsVolume, 0, 1);
            if (dto.CameraEye.Length == 3) _cameraEye = new Point3D(dto.CameraEye[0], dto.CameraEye[1], dto.CameraEye[2]);
            _hasInteractiveCameraPose = true;
            _yaw = dto.Yaw; _pitch = Math.Clamp(dto.Pitch, -1.52, 1.52);
            _favoriteIds.Clear();
            foreach (string id in dto.Favorites)
            {
                if (_favoriteIds.Count >= 9) break;
                if (blocksById.ContainsKey(id)) _favoriteIds.Add(id);
            }
            _recentIds.Clear();
            foreach (string id in dto.Recent)
            {
                if (_recentIds.Count >= 9) break;
                if (blocksById.ContainsKey(id)) _recentIds.AddLast(id);
            }
            _activeTab = dto.ActiveTab == "export" ? "worlds" : new[] { "modes", "blocks", "brush", "selection", "structures", "waypoints", "attributes", "settings", "worlds", "keybinds" }.Contains(dto.ActiveTab) ? dto.ActiveTab : "blocks";
            ExportNameBox.Text = string.IsNullOrWhiteSpace(dto.ExportName) ? "my_chunk_build" : dto.ExportName;
            _undo.Clear(); _redo.Clear(); _smallUndo.Clear(); _smallRedo.Clear(); _strokeUndoCaptured = false;
            RebuildWorldGuides();
            RebuildWorldVisuals();
            SyncUiFromState();
            UpdateSelectionAfterLoad();
            RenderQuickAccess();
            SwitchTab(_activeTab);
            UpdateCamera();
        }
        finally { _loadingProject = false; }
        ScheduleAutosave();
    }

}
