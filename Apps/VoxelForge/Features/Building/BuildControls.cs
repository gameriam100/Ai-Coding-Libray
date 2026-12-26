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

public partial class MainWindow
{
    private void PaletteBlock_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string id) SelectBlock(id);
    }

    private void SelectBlock(string id)
    {
        var block = _blocks.FirstOrDefault(b => b.Id == id);
        if (block is null) return;
        if (block.IsHidden && NormalizeHiddenBlock(block) is { } visible) block = visible;
        else if (block.Id != SelectedBlock.Id) _placementOrientation = default;
        if (_isBuildingCustomBlock && block.ColorSourceId != SolidColorSource) return;
        SelectedBlock = block;
        AssignHotbarSlot(block.Id);
        if (block.Category == _activeCategory)
        {
            var palette = GetActivePaletteBlocks();
            int paletteIndex = palette.FindIndex(item => item.Id == block.Id);
            if (paletteIndex >= 0) _activePaletteIndex = paletteIndex;
        }
        SelectedBlockLabel.Text = block.Name;
        SelectedBlockPreview.Background = PixelPreviewBrush(DisplayTexture(block));
        UpdateColorPicker();
        HighlightBlockTiles();
        _recentIds.Remove(block.Id);
        _recentIds.AddFirst(block.Id);
        while (_recentIds.Count > 9) _recentIds.RemoveLast();
        RenderQuickAccess();
        SaveQuickAccess();
        SaveUserSettings();
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private bool _startTabChosen;

    private void RenderQuickAccess()
    {
        // An empty Stars tab shows a new player nothing to build with.
        if (!_startTabChosen)
        {
            _startTabChosen = true;
            if (_favoriteIds.Count == 0) ShowCategory("terrain");
        }
        RenderQuickRow(FavoriteBlocksPanel, _favoriteIds.Select(id => _blocks.FirstOrDefault(b => b.Id == id)).Where(b => b is not null).Cast<BlockDefinition>().Take(9).ToList(), true);
        RenderQuickRow(RecentBlocksPanel, _recentIds.Select(id => _blocks.FirstOrDefault(b => b.Id == id)).Where(b => b is not null).Cast<BlockDefinition>().Take(9).ToList(), false);
    }

    private void RenderQuickRow(Panel panel, List<BlockDefinition> blocks, bool favorites)
    {
        panel.Children.Clear();
        foreach (BlockDefinition block in blocks)
        {
            Button button = CreateBlockTile(block);
            if (favorites)
            {
                var menu = new ContextMenu();
                var remove = new MenuItem { Header = "Unstar" };
                remove.Click += (_, _) =>
                {
                    _favoriteIds.Remove(block.Id);
                    RenderQuickAccess();
                    SaveQuickAccess();
                };
                menu.Items.Add(remove);
                button.ContextMenu = menu;
            }
            panel.Children.Add(button);
        }
        HighlightBlockTiles();
    }

    private void ToggleFavorite(string blockId)
    {
        if (_favoriteIds.Contains(blockId)) _favoriteIds.Remove(blockId);
        else
        {
            if (_favoriteIds.Count >= 9)
            {
                ShowStatus("Stars full");
                return;
            }
            _favoriteIds.Add(blockId);
        }
        RenderQuickAccess();
        SaveQuickAccess();
    }

    private void LoadQuickAccess()
    {
        try
        {
            if (!File.Exists(QuickAccessPath)) return;
            var data = JsonSerializer.Deserialize<QuickAccessDto>(File.ReadAllText(QuickAccessPath), JsonOptions);
            if (data is null) return;
            data.Favorites ??= [];
            data.Recent ??= [];
            foreach (var id in data.Favorites.Where(id => !string.IsNullOrWhiteSpace(id) && _blocks.Any(b => b.Id == id)).Take(9)) _favoriteIds.Add(id);
            foreach (var id in data.Recent.Where(id => !string.IsNullOrWhiteSpace(id) && _blocks.Any(b => b.Id == id)).Take(9)) _recentIds.AddLast(id);
        }
        catch { _favoriteIds.Clear(); _recentIds.Clear(); }
    }

    private void SaveQuickAccess()
    {
        if (_exitPersistenceDisabled) return;
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(QuickAccessPath, JsonSerializer.Serialize(new QuickAccessDto { Favorites = _favoriteIds.ToList(), Recent = _recentIds.ToList() }, JsonOptions));
        }
        catch { }
    }

    private void DrawingPlaneBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || DrawingPlaneBox.SelectedItem is not ComboBoxItem item) return;
        _drawingPlane = item.Content?.ToString() ?? "Floor";
        _drawingAxis = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        SaveUserSettings();
    }

    private void BrushShapeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || BrushShapeBox.SelectedItem is not ComboBoxItem item) return;
        _brushShape = item.Content?.ToString() ?? "Cube";
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        SaveUserSettings();
    }

    private void BrushSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _brushSize = Math.Clamp((int)Math.Round(BrushSizeSlider.Value), 1, 16);
        UpdateBrushSizeLabel();
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        SaveUserSettings();
    }

    private void UpdateBrushSizeLabel() => BrushSizeValue.Text = _brushMode == "Drawing" ? $"{_brushSize}×{_brushSize}" : _brushMode == "Paint" ? $"{_brushSize} paint" : $"{_brushSize}³";

    private void MirrorBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _mirrorX = MirrorXBox.IsChecked == true;
        _mirrorY = MirrorYBox.IsChecked == true;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        SaveUserSettings();
    }

    private void SetConnectedBlocksEnabled(bool enabled, bool save)
    {
        if (enabled == _connectedBlocks) return;
        SetEditorMode(enabled ? "Connected Blocks" : "Vanilla", updateControl: true, save: save);
        ShowStatus(enabled ? "Connected on" : "Connected off");
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

}
