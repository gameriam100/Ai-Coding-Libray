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
        if (_isBuildingCustomBlock && block.ColorSourceId != SolidColorSource) return;
        SelectedBlock = block;
        if (block.Category == _activeCategory)
        {
            var palette = GetActivePaletteBlocks();
            int paletteIndex = palette.FindIndex(item => item.Id == block.Id);
            if (paletteIndex >= 0) _activePaletteIndex = paletteIndex;
        }
        SelectedBlockLabel.Text = block.Name;
        SelectedBlockPreview.Background = PixelPreviewBrush(block.Texture!);
        ColorCustomizerPanel.Visibility = block.Category == "color" ? Visibility.Visible : Visibility.Collapsed;
        if (block.Category == "color")
        {
            _pendingColorBlock = block;
            _pendingBlockColor = block.Color;
            ColorWheelImage.Source ??= CreateColorWheelBitmap();
            UpdateColorSelectionPreview();
        }
        _recentIds.Remove(block.Id);
        _recentIds.AddFirst(block.Id);
        while (_recentIds.Count > 9) _recentIds.RemoveLast();
        RenderQuickAccess();
        SaveQuickAccess();
        SaveUserSettings();
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void RenderQuickAccess()
    {
        RenderQuickRow(FavoriteBlocksPanel, _favoriteIds.Select(id => _blocks.FirstOrDefault(b => b.Id == id)).Where(b => b is not null).Cast<BlockDefinition>().Take(9).ToList(), true);
        RenderQuickRow(RecentBlocksPanel, _recentIds.Select(id => _blocks.FirstOrDefault(b => b.Id == id)).Where(b => b is not null).Cast<BlockDefinition>().Take(9).ToList(), false);
    }

    private void RenderQuickRow(Panel panel, List<BlockDefinition> blocks, bool favorites)
    {
        panel.Children.Clear();
        foreach (BlockDefinition block in blocks)
        {
            var button = new Button
            {
                Tag = block.Id,
                ToolTip = block.Name,
                Width = 34,
                Height = 34,
                MinWidth = 34,
                MaxWidth = 34,
                Padding = new Thickness(1),
                Margin = new Thickness(2),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromRgb(219, 227, 236)),
                Background = PixelPreviewBrush(block.Texture!)
            };
            button.Click += PaletteBlock_Click;
            if (favorites)
            {
                var menu = new ContextMenu();
                var remove = new MenuItem { Header = "Remove favorite" };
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
    }

    private void ToggleFavorite(string blockId)
    {
        if (_favoriteIds.Contains(blockId)) _favoriteIds.Remove(blockId);
        else
        {
            if (_favoriteIds.Count >= 9)
            {
                ShowStatus("Favorites full (9/9). Remove one before adding another.");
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
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(QuickAccessPath, JsonSerializer.Serialize(new QuickAccessDto { Favorites = _favoriteIds.ToList(), Recent = _recentIds.ToList() }, JsonOptions));
        }
        catch { }
    }

    private void BrushModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || BrushModeBox.SelectedItem is not ComboBoxItem item) return;
        string brushMode = item.Content?.ToString() ?? "Vanilla";
        SetEditorMode(brushMode switch
        {
            "Drawing" => "Drawing",
            "Paint" => "Painting",
            _ => "Vanilla"
        }, updateControl: true, save: true);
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

    private void ConnectedBlocksBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SetConnectedBlocksEnabled(ConnectedBlocksBox.IsChecked == true, save: true);
    }

    private void SetConnectedBlocksEnabled(bool enabled, bool save)
    {
        if (_connectedBlocks != enabled &&
            (_leftDragging || _rightDragging || _strokeActive || _selectionDrag is not null ||
             _smallPlaceStrokeCells.Count > 0))
            FinalizePointerInteractions(preserveDrawingAxis: true);

        _connectedBlocks = enabled;
        bool previousSuppression = _suppressUiEvents;
        _suppressUiEvents = true;
        try { ConnectedBlocksBox.IsChecked = enabled; }
        finally { _suppressUiEvents = previousSuppression; }
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        ShowStatus(enabled ? "Connected block editing enabled." : "Connected block editing disabled.");
        if (save) SaveUserSettings();
    }

    private void BuildSpeed_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string speed)
        {
            _buildSpeed = speed;
            UpdateSpeedButtonStyles();
            SaveUserSettings();
        }
    }

    private void PlaceSpeed_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string speed)
        {
            _placeSpeed = speed;
            UpdateSpeedButtonStyles();
            SaveUserSettings();
        }
    }

    private void UpdateSpeedButtonStyles()
    {
        StyleSpeedRow(BreakSpeedPanel, _buildSpeed);
        StyleSpeedRow(PlaceSpeedPanel, _placeSpeed);
    }

    private static void StyleSpeedRow(Panel panel, string selected)
    {
        foreach (var button in panel.Children.OfType<Button>())
        {
            bool active = string.Equals(button.Tag as string, selected, StringComparison.OrdinalIgnoreCase);
            button.Background = active ? new SolidColorBrush(Color.FromRgb(239, 246, 255)) : Brushes.White;
            button.Foreground = active ? new SolidColorBrush(Color.FromRgb(29, 78, 216)) : new SolidColorBrush(Color.FromRgb(71, 85, 105));
            button.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(147, 197, 253)) : new SolidColorBrush(Color.FromRgb(219, 227, 236));
            button.BorderThickness = new Thickness(1);
        }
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
