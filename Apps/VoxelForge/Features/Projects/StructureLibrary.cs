using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace VoxelForge.Native;

/// <summary>Saved structures: one VoxelClip file each, placed like a paste.</summary>
public partial class MainWindow
{
    private int _structureListRequest;
    private int _structureLoadRequest;

    private async void SaveStructure_Click(object sender, RoutedEventArgs e) => await SaveStructureAsync();

    private async Task SaveStructureAsync()
    {
        if (_selectionOperationInProgress || !TryGetSelectionBox(out Cell min, out Cell max)) return;
        SaveStructureButton.IsEnabled = false;
        try
        {
            VoxelClip? clip = await CaptureClipAsync(min, max);
            if (clip is null) return;
            if (clip.BlockCount == 0 && clip.MicroCount == 0) { ShowStatus("Empty"); return; }
            string name = StructureNameBox.Text.Trim();
            clip.Name = name.Length == 0 ? $"Structure {_structures.Count + 1}" : name[..Math.Min(40, name.Length)];
            clip.Definitions = CustomDefinitions(clip);
            string folder = StructuresFolder;
            await Task.Run(() => StructureStore.Save(folder, clip));
            await LoadStructuresAsync();
            ShowStatus($"\u2714 {clip.Name}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Save failed: {exception}");
            ShowStatus("Save failed");
        }
        finally { SaveStructureButton.IsEnabled = true; }
    }

    private void LoadStructures()
    {
        // A tap on the entry that is still selected raises no SelectionChanged.
        StructuresListBox.PreviewMouseLeftButtonDown -= StructuresList_PointerDown;
        StructuresListBox.PreviewMouseLeftButtonDown += StructuresList_PointerDown;
        StructuresListBox.PreviewMouseLeftButtonUp -= StructuresList_PointerUp;
        StructuresListBox.PreviewMouseLeftButtonUp += StructuresList_PointerUp;
        _ = LoadStructuresAsync();
    }

    private bool _pressedSelectedStructure;

    private void StructuresList_PointerDown(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        _pressedSelectedStructure = e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(StructuresListBox, source) is ListBoxItem { IsSelected: true };

    private async void StructuresList_PointerUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        bool again = _pressedSelectedStructure;
        _pressedSelectedStructure = false;
        if (again && (_ghostClip is null || _ghostKind != GhostKind.Structure)) await PickStructureAsync();
    }

    private async Task LoadStructuresAsync()
    {
        int request = ++_structureListRequest;
        string folder = StructuresFolder;
        try
        {
            List<StructureInfo> found = await Task.Run(() => StructureStore.List(folder));
            if (request != _structureListRequest) return;
            _structures.Clear();
            foreach (StructureInfo info in found) _structures.Add(info);
            FilterStructures();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Structures failed: {exception}");
            ShowStatus("Structures failed");
        }
    }

    private void StructureSearch_TextChanged(object sender, TextChangedEventArgs e) => FilterStructures();

    private void FilterStructures()
    {
        string query = StructureSearchBox?.Text?.Trim() ?? "";
        StructuresListBox.ItemsSource = string.IsNullOrWhiteSpace(query)
            ? _structures
            : _structures.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private async void StructuresList_SelectionChanged(object sender, SelectionChangedEventArgs e) => await PickStructureAsync();

    private async void PlaceStructure_Click(object sender, RoutedEventArgs e) => await PickStructureAsync();

    /// <summary>Reads the listed structure and puts it under the pointer as a ghost.</summary>
    private async Task PickStructureAsync()
    {
        if (StructuresListBox.SelectedItem is not StructureInfo info) return;
        int request = ++_structureLoadRequest;
        try
        {
            VoxelClip clip = await Task.Run(() => StructureStore.Load(info.FilePath));
            RestoreDefinitions(clip);
            if (request == _structureLoadRequest && _editorMode == "Structures") SetGhost(clip, GhostKind.Structure);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.WriteLine($"Load failed: {exception}");
            ShowStatus("Load failed");
        }
    }

    /// <summary>The library is shared by all worlds, so a structure carries its custom blocks.</summary>
    private List<JsonElement> CustomDefinitions(VoxelClip clip)
    {
        var ids = clip.Palette
            .Select(id => BlockOrientation.TryParse(id, out string baseId, out _) ? baseId : id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _blocks.Where(b => b.Category == "custom" && b.BaseId is null && ids.Contains(b.Id))
            .Select(b => JsonSerializer.SerializeToElement(CustomTextureDto(b), JsonOptions)).ToList();
    }

    /// <summary>Adds the custom blocks this session does not know yet.</summary>
    private void RestoreDefinitions(VoxelClip clip)
    {
        bool added = false;
        foreach (JsonElement definition in clip.Definitions ?? [])
        {
            CustomTextureBlockDto? dto;
            try { dto = definition.Deserialize<CustomTextureBlockDto>(JsonOptions); }
            catch (JsonException) { continue; }
            if (dto?.Id is null || _blocks.Any(b => b.Id.Equals(dto.Id, StringComparison.OrdinalIgnoreCase))) continue;
            int count = _blocks.Count;
            RestoreCustomTextureBlock(dto);
            added |= _blocks.Count != count;
        }
        if (!added) return;
        _paletteBlocksCache.Remove("custom");
        _paletteElementCache.Remove("custom");
        _glAtlasRevision++;
    }

    private void DeleteStructure_Click(object sender, RoutedEventArgs e)
    {
        if (StructuresListBox.SelectedItem is not StructureInfo info) return;
        if (!TouchDialog.Confirm(this, UiScale, $"Delete {info.Name}?")) return;
        try
        {
            StructureStore.Remove(info.FilePath);
            CancelGhost();
            LoadStructures();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Delete failed: {exception}");
            ShowStatus("Delete failed");
        }
    }
}
