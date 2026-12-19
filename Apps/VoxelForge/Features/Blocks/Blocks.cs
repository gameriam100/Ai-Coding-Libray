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
    private void TabNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string tab) SwitchTab(tab);
    }

    private bool IsSelectionToolActive() => _activeTab is "selection" or "structures";

    private void SwitchTab(string tab)
    {
        bool selectionToolWasActive = IsSelectionToolActive();
        _activeTab = tab;
        SectionBlocks.Visibility = tab == "blocks" ? Visibility.Visible : Visibility.Collapsed;
        SectionBrush.Visibility = tab == "brush" ? Visibility.Visible : Visibility.Collapsed;
        SectionSelection.Visibility = tab == "selection" ? Visibility.Visible : Visibility.Collapsed;
        SectionStructures.Visibility = tab == "structures" ? Visibility.Visible : Visibility.Collapsed;
        SectionWaypoints.Visibility = tab == "waypoints" ? Visibility.Visible : Visibility.Collapsed;
        SectionSettings.Visibility = tab == "settings" ? Visibility.Visible : Visibility.Collapsed;
        SectionExport.Visibility = tab == "export" ? Visibility.Visible : Visibility.Collapsed;
        SectionKeybinds.Visibility = tab == "keybinds" ? Visibility.Visible : Visibility.Collapsed;
        PaneTitle.Text = tab switch
        {
            "blocks" => "Blocks", "brush" => "Brush", "selection" => "Selection", "structures" => "Structures",
            "waypoints" => "Waypoints", "settings" => "Settings", "export" => "Export", _ => "Keybinds"
        };
        SetNavigationButtonState(NavBlocks, tab);
        SetNavigationButtonState(NavBrush, tab);
        SetNavigationButtonState(NavSelection, tab);
        SetNavigationButtonState(NavStructures, tab);
        SetNavigationButtonState(NavWaypoints, tab);
        SetNavigationButtonState(NavSettings, tab);
        SetNavigationButtonState(NavExport, tab);
        SetNavigationButtonState(NavKeybinds, tab);
        // Selection overlays and hover previews only depend on whether a selection
        // tool is active. Avoid rebuilding geometry and ray-picking on unrelated
        // tab changes (for example Blocks -> Brush -> Settings).
        if (selectionToolWasActive != IsSelectionToolActive())
        {
            UpdateSelectionVisual();
            UpdatePreview(_lastPreviewPoint);
        }
    }

    private static readonly SolidColorBrush ActiveNavigationBackground = CreateFrozenNavigationBrush(Color.FromRgb(234, 242, 255));
    private static readonly SolidColorBrush ActiveNavigationBorder = CreateFrozenNavigationBrush(Color.FromRgb(147, 197, 253));
    private static readonly SolidColorBrush ActiveNavigationForeground = CreateFrozenNavigationBrush(Color.FromRgb(29, 78, 216));
    private static readonly SolidColorBrush InactiveNavigationForeground = CreateFrozenNavigationBrush(Color.FromRgb(100, 116, 139));

    private static SolidColorBrush CreateFrozenNavigationBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static void SetNavigationButtonState(Button button, string activeTab)
    {
        bool active = Equals(button.Tag, activeTab);
        button.Background = active ? ActiveNavigationBackground : Brushes.Transparent;
        button.BorderBrush = active ? ActiveNavigationBorder : Brushes.Transparent;
        button.Foreground = active ? ActiveNavigationForeground : InactiveNavigationForeground;
    }

    private void TogglePin_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        PinButton.Content = _isPinned ? "📌" : "📍";
        PinButton.ToolTip = _isPinned
            ? "Pinned: viewport clicks keep this menu open"
            : "Unpinned: viewport clicks enter first-person mode";
        PinButton.Background = _isPinned ? new SolidColorBrush(Color.FromRgb(234, 242, 255)) : Brushes.White;
        SaveUserSettings();
    }

    private void ToggleSidebar()
    {
        if (!_isInteractive) EnterInteractiveMode();
        else if (_interactiveMenuOpen) CloseInteractiveMenu();
        else OpenInteractiveMenu();
    }

    private void BlockCategory_Click(object sender, RoutedEventArgs e) { }

    private void Category_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string category) return;
        _activeCategory = category;
        BlockPaletteTitle.Text = category switch { "terrain" => "Nature", "wool" => "Wool", _ => "Concrete" };
        BlockHomeScreen.Visibility = Visibility.Collapsed;
        BlockPaletteScreen.Visibility = Visibility.Visible;
        PopulateBlockPalette();
    }

    private void BackToCategories_Click(object sender, RoutedEventArgs e)
    {
        BlockPaletteScreen.Visibility = Visibility.Collapsed;
        BlockHomeScreen.Visibility = Visibility.Visible;
    }

    private List<BlockDefinition> GetActivePaletteBlocks()
    {
        if (_paletteBlocksCache.TryGetValue(_activeCategory, out var cached)) return cached;
        var blocks = _blocks.Where(block => block.Category == _activeCategory).ToList();
        _paletteBlocksCache[_activeCategory] = blocks;
        return blocks;
    }

    private void PopulateBlockPalette(bool forceRebuild = false)
    {
        if (forceRebuild) _paletteElementCache.Clear();
        if (!_paletteElementCache.TryGetValue(_activeCategory, out var elements))
        {
            elements = new List<UIElement>();
            foreach (var block in GetActivePaletteBlocks())
            {
                var wrapper = new Grid { Width = 56, Height = 58, Margin = new Thickness(2) };
                var select = new Button
                {
                    Tag = block.Id,
                    ToolTip = block.Name,
                    Background = PixelPreviewBrush(block.Texture!),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(219, 227, 236)),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(2),
                    Margin = new Thickness(0, 0, 0, 13)
                };
                select.Click += PaletteBlock_Click;
                var context = new ContextMenu();
                var favoriteItem = new MenuItem { Header = _favoriteIds.Contains(block.Id) ? "Remove favorite" : "Add to favorites" };
                favoriteItem.Click += (_, _) => ToggleFavorite(block.Id);
                context.Items.Add(favoriteItem);
                context.Opened += (_, _) => favoriteItem.Header = _favoriteIds.Contains(block.Id) ? "Remove favorite" : "Add to favorites";
                select.ContextMenu = context;
                var label = new TextBlock { Text = ShortBlockName(block.Name), FontSize = 8, Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)), TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Stretch, TextTrimming = TextTrimming.CharacterEllipsis };
                wrapper.Children.Add(select);
                wrapper.Children.Add(label);
                elements.Add(wrapper);
            }
            _paletteElementCache[_activeCategory] = elements;
        }

        BlockPaletteGrid.Children.Clear();
        foreach (var element in elements) BlockPaletteGrid.Children.Add(element);

        var paletteBlocks = GetActivePaletteBlocks();
        int selectedIndex = paletteBlocks.FindIndex(b => b.Id == SelectedBlock.Id);
        if (selectedIndex >= 0) _activePaletteIndex = selectedIndex;
        else _activePaletteIndex = Math.Clamp(_activePaletteIndex, 0, Math.Max(0, paletteBlocks.Count - 1));
    }

    private void BlockPalette_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (BlockPaletteScreen.Visibility != Visibility.Visible) return;
        var blocks = GetActivePaletteBlocks();
        if (blocks.Count == 0) return;
        if (e.Delta == 0) return;
        int increment = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 5 : 1;
        _activePaletteIndex = Math.Clamp(_activePaletteIndex + (e.Delta < 0 ? increment : -increment), 0, blocks.Count - 1);
        SelectBlock(blocks[_activePaletteIndex].Id);
        e.Handled = true;
    }

    private static string ShortBlockName(string value) => value.Replace(" Concrete", "").Replace(" Wool", "");

    private void PaletteBlock_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string id) SelectBlock(id);
    }

    private void SelectBlock(string id)
    {
        var block = _blocks.FirstOrDefault(b => b.Id == id);
        if (block is null) return;
        SelectedBlock = block;
        if (block.Category == _activeCategory)
        {
            var palette = GetActivePaletteBlocks();
            int paletteIndex = palette.FindIndex(item => item.Id == block.Id);
            if (paletteIndex >= 0) _activePaletteIndex = paletteIndex;
        }
        SelectedBlockLabel.Text = block.Name;
        SelectedBlockPreview.Background = PixelPreviewBrush(block.Texture!);
        _recentIds.Remove(block.Id);
        _recentIds.AddFirst(block.Id);
        while (_recentIds.Count > 9) _recentIds.RemoveLast();
        RenderQuickAccess();
        SaveQuickAccess();
        SaveUserSettings();
        UpdatePreview(_lastPreviewPoint);
    }

    private void RenderQuickAccess()
    {
        RenderQuickRow(FavoriteBlocksPanel, _favoriteIds.Select(id => _blocks.FirstOrDefault(b => b.Id == id)).Where(b => b is not null).Cast<BlockDefinition>().Take(9).ToList(), true);
        RenderQuickRow(RecentBlocksPanel, _recentIds.Select(id => _blocks.FirstOrDefault(b => b.Id == id)).Where(b => b is not null).Cast<BlockDefinition>().Take(9).ToList(), false);
    }

    private void RenderQuickRow(Panel panel, List<BlockDefinition> blocks, bool favorites)
    {
        if (panel.Children.Count != 9)
        {
            panel.Children.Clear();
            for (int i = 0; i < 9; i++)
            {
                var button = new Button
                {
                    Padding = new Thickness(1),
                    Margin = new Thickness(1),
                    Height = 27,
                    MinWidth = 0,
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(219, 227, 236)),
                    Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                    IsEnabled = false
                };
                button.Click += PaletteBlock_Click;
                if (favorites)
                {
                    var menu = new ContextMenu();
                    var remove = new MenuItem { Header = "Remove favorite" };
                    remove.Click += (_, _) =>
                    {
                        if (button.Tag is string id)
                        {
                            _favoriteIds.Remove(id);
                            RenderQuickAccess();
                            SaveQuickAccess();
                        }
                    };
                    menu.Items.Add(remove);
                    menu.Opened += (_, _) => remove.Header = button.Tag is string id && _favoriteIds.Contains(id) ? "Remove favorite" : "Favorite slot";
                    button.ContextMenu = menu;
                }
                panel.Children.Add(button);
            }
        }

        for (int i = 0; i < 9; i++)
        {
            if (panel.Children[i] is not Button button) continue;
            bool hasBlock = i < blocks.Count;
            if (hasBlock)
            {
                var block = blocks[i];
                button.Tag = block.Id;
                button.ToolTip = block.Name;
                button.Background = PixelPreviewBrush(block.Texture!);
                button.IsEnabled = true;
            }
            else
            {
                button.Tag = null;
                button.ToolTip = null;
                button.Background = new SolidColorBrush(Color.FromRgb(248, 250, 252));
                button.IsEnabled = false;
            }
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
        _brushMode = item.Content?.ToString() ?? "Vanilla";
        bool drawingMode = _brushMode == "Drawing";
        DrawingOptionsPanel.Visibility = drawingMode ? Visibility.Visible : Visibility.Collapsed;
        PlaceSpeedLabel.Visibility = drawingMode ? Visibility.Collapsed : Visibility.Visible;
        PlaceSpeedPanel.Visibility = drawingMode ? Visibility.Collapsed : Visibility.Visible;
        UpdateBrushSizeLabel();
        UpdatePreview(_lastPreviewPoint);
        SaveUserSettings();
    }

    private void DrawingPlaneBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || DrawingPlaneBox.SelectedItem is not ComboBoxItem item) return;
        _drawingPlane = item.Content?.ToString() ?? "Floor";
        _drawingAxis = null;
        UpdatePreview(_lastPreviewPoint);
        SaveUserSettings();
    }

    private void BrushShapeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || BrushShapeBox.SelectedItem is not ComboBoxItem item) return;
        _brushShape = item.Content?.ToString() ?? "Cube";
        UpdatePreview(_lastPreviewPoint);
        SaveUserSettings();
    }

    private void BrushSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _brushSize = Math.Clamp((int)Math.Round(BrushSizeSlider.Value), 1, 16);
        UpdateBrushSizeLabel();
        UpdatePreview(_lastPreviewPoint);
        SaveUserSettings();
    }

    private void UpdateBrushSizeLabel() => BrushSizeValue.Text = _brushMode == "Drawing" ? $"{_brushSize}×{_brushSize}" : _brushMode == "Paint" ? $"{_brushSize} paint" : $"{_brushSize}³";

    private void MirrorBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _mirrorX = MirrorXBox.IsChecked == true;
        _mirrorY = MirrorYBox.IsChecked == true;
        UpdatePreview(_lastPreviewPoint);
        SaveUserSettings();
    }

    private void ConnectedBlocksBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _connectedBlocks = ConnectedBlocksBox.IsChecked == true;
        ShowStatus(_connectedBlocks ? "Connected block editing enabled." : "Connected block editing disabled.");
        SaveUserSettings();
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
