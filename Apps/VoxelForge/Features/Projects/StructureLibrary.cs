using System.IO;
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
            string folder = StructuresFolder;
            await Task.Run(() => StructureStore.Save(folder, clip));
            await LoadStructuresAsync();
            ShowStatus($"\u2714 {clip.Name}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Save failed: {exception.Message}");
        }
        finally { SaveStructureButton.IsEnabled = true; }
    }

    private void LoadStructures() => _ = LoadStructuresAsync();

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
            ShowStatus($"Structures: {exception.Message}");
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
            if (request == _structureLoadRequest && _editorMode == "Structures") SetGhost(clip, GhostKind.Structure);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStatus($"Could not load: {exception.Message}");
        }
    }

    private void DeleteStructure_Click(object sender, RoutedEventArgs e)
    {
        if (StructuresListBox.SelectedItem is not StructureInfo info) return;
        if (MessageBox.Show(this, $"Delete {info.Name}?", "VoxelForge", MessageBoxButton.YesNo, MessageBoxImage.Question) !=
            MessageBoxResult.Yes) return;
        try
        {
            StructureStore.Remove(info.FilePath);
            CancelGhost();
            LoadStructures();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Delete failed: {exception.Message}");
        }
    }
}
