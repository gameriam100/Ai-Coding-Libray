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
        bool changed = _smallVoxels.HasAny || _voxels.Count != loadedBlocks.Count;
        if (!changed)
        {
            foreach (KeyValuePair<Cell, BlockDefinition> pair in loadedBlocks)
            {
                if (!_voxels.TryGetValue(pair.Key, out BlockDefinition? current) ||
                    !string.Equals(current.Id, pair.Value.Id, StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                    break;
                }
            }
        }

        if (!changed)
        {
            ShowStatus($"The current build already matches {record.Name}.");
            return;
        }

        PushUndo();
        _collisionOccupancy.Clear();
        _smallVoxels.Clear();
        _voxels.ReplaceAll(loadedBlocks);
        RebuildWorldVisuals();
        ScheduleAutosave();
        ShowStatus($"Replaced the build with {record.Name}.");
    }

    private void DeleteStructure_Click(object sender, RoutedEventArgs e)
    {
        if (StructuresListBox.SelectedItem is not StructureRecord record) return;
        if (record.FilePath is not null && File.Exists(record.FilePath)) File.Delete(record.FilePath);
        LoadStructures();
        ShowStatus($"Deleted structure: {record.Name}.");
    }

}
