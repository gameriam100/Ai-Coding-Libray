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
    private void SwitchTab(string tab) => OpenMenuSection(tab);

    private void MenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string section)
            OpenMenuSection(section);
    }

    private void EditorModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || EditorModeBox.SelectedItem is not ComboBoxItem item) return;
        SetEditorMode(item.Content?.ToString() ?? "Vanilla", updateControl: false, save: true);
    }

    private void SetEditorMode(string mode, bool updateControl, bool save)
    {
        string nextMode = mode is "Vanilla" or "Drawing" or "Painting" or "Structures" or "3D Blocks"
            ? mode : "Vanilla";
        string nextBrushMode = nextMode switch
        {
            "Drawing" => "Drawing",
            "Painting" => "Paint",
            _ => "Vanilla"
        };
        if ((_editorMode != nextMode || _brushMode != nextBrushMode) &&
            (_leftDragging || _rightDragging || _strokeActive || _selectionDrag is not null ||
             _smallPlaceStrokeCells.Count > 0))
            FinalizePointerInteractions(preserveDrawingAxis: true);

        _editorMode = nextMode;
        _brushMode = nextBrushMode;
        SyncEditorModeControls(updateEditorMode: updateControl);
        UpdateBrushSizeLabel();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        if (save) SaveUserSettings();
    }

    private void SyncEditorModeControls(bool updateEditorMode)
    {
        bool previousSuppression = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            if (updateEditorMode)
                EditorModeBox.SelectedItem = EditorModeBox.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(x => string.Equals(x.Content?.ToString(), _editorMode, StringComparison.Ordinal));
            BrushModeBox.SelectedIndex = _brushMode switch { "Drawing" => 1, "Paint" => 2, _ => 0 };
            SelectionModeBox.IsChecked = _selectionModeEnabled;
        }
        finally
        {
            _suppressUiEvents = previousSuppression;
        }

        ApplyEditorModeLayout();
        ApplySelectionModeLayout();
    }

    private void SetSelectionModeEnabled(bool enabled, bool save)
    {
        bool changed = _selectionModeEnabled != enabled;
        _selectionModeEnabled = enabled;
        if (!enabled && _selectionDrag is null)
            _selectionPickMode = 0;
        SyncEditorModeControls(updateEditorMode: false);
        if (changed)
        {
            UpdateSelectionVisual();
            _lastPreviewSignature = null;
            UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        }
        if (save) SaveUserSettings();
    }

    private void ApplyEditorModeLayout()
    {
        bool brushMode = _editorMode is "Vanilla" or "Drawing" or "Painting";
        SectionBrush.Visibility = brushMode ? Visibility.Visible : Visibility.Collapsed;
        SectionStructures.Visibility = _editorMode == "Structures" ? Visibility.Visible : Visibility.Collapsed;
        ThreeDBlocksModePanel.Visibility = _editorMode == "3D Blocks" ? Visibility.Visible : Visibility.Collapsed;
        DrawingOptionsPanel.Visibility = _brushMode == "Drawing" ? Visibility.Visible : Visibility.Collapsed;
        PlaceSpeedLabel.Visibility = _brushMode == "Drawing" ? Visibility.Collapsed : Visibility.Visible;
        PlaceSpeedPanel.Visibility = _brushMode == "Drawing" ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SelectedBlockShortcut_Click(object sender, RoutedEventArgs e)
    {
        OpenMenuSection("blocks");
        if (_isBuildingCustomBlock)
        {
            BlockHomeScreen.Visibility = Visibility.Collapsed;
            BlockPaletteScreen.Visibility = Visibility.Collapsed;
            if (FindName("CustomBlockMakerPanel") is FrameworkElement makerPanel)
                makerPanel.Visibility = Visibility.Visible;
            if (FindName("CustomBlocksCategoryButton") is Button customCategory)
                customCategory.Visibility = Visibility.Collapsed;
        }
    }

    private bool IsSelectionToolActive() => _selectionModeEnabled || _selectionDrag is not null;

    private void OpenMenuSection(string section)
    {
        bool selectionToolWasActive = IsSelectionToolActive();
        bool attributesWereActive = _activeTab == "attributes";
        if (section == "brush") section = "modes";
        if (section == "selection")
        {
            SetSelectionModeEnabled(true, save: true);
            section = "modes";
        }
        if (section == "structures")
        {
            SetEditorMode("Structures", updateControl: true, save: false);
            section = "modes";
        }

        _activeTab = section;
        SectionMenu.Visibility = section == "menu" ? Visibility.Visible : Visibility.Collapsed;
        SectionModes.Visibility = section == "modes" ? Visibility.Visible : Visibility.Collapsed;
        SectionBlocks.Visibility = section == "blocks" ? Visibility.Visible : Visibility.Collapsed;
        SectionMaker.Visibility = section == "maker" ? Visibility.Visible : Visibility.Collapsed;
        if (section == "blocks" && _isBuildingCustomBlock) SetMakerColorScreen(true);
        SectionWaypoints.Visibility = section == "waypoints" ? Visibility.Visible : Visibility.Collapsed;
        SectionAttributes.Visibility = section == "attributes" ? Visibility.Visible : Visibility.Collapsed;
        SectionSettings.Visibility = section == "settings" ? Visibility.Visible : Visibility.Collapsed;
        SectionWorlds.Visibility = section == "worlds" || section == "export" ? Visibility.Visible : Visibility.Collapsed;
        SectionKeybinds.Visibility = section == "keybinds" ? Visibility.Visible : Visibility.Collapsed;
        BackMenuButton.Visibility = section == "menu" ? Visibility.Collapsed : Visibility.Visible;
        BackMenuButton.Content = "‹ Menu";
        PaneTitle.Text = section switch
        {
            "menu" => "Menu",
            "modes" => "Build",
            "blocks" => "Blocks",
            "maker" => "3D Maker",
            "waypoints" => "Waypoints",
            "attributes" => "Attributes",
            "settings" => "Settings",
            "worlds" or "export" => "Worlds",
            "keybinds" => "Keybinds",
            _ => "Menu"
        };
        if (section == "modes")
            SyncEditorModeControls(updateEditorMode: false);
        if (section == "settings")
            ShowSettingsMenu();

        if (selectionToolWasActive != IsSelectionToolActive())
        {
            UpdateSelectionVisual();
            _lastPreviewSignature = null;
            UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        }
        if (attributesWereActive || section == "attributes")
        {
            UpdateAttributesPanel();
            UpdateSelectionVisual();
        }
    }

    private void BackMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == "settings" && _activeSettingsPage != "menu")
        {
            ShowSettingsMenu();
            return;
        }

        OpenMenuSection("menu");
    }

    private void EnterViewport_Click(object sender, RoutedEventArgs e)
    {
        if (_isInteractive && _interactiveMenuOpen)
            CloseInteractiveMenu();
        else
            EnterInteractiveMode();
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
        if (_isBuildingCustomBlock && category == "custom")
        {
            ShowStatus("Custom 3D blocks cannot be placed inside the 3D Block Maker.");
            return;
        }
        _activeCategory = category;
        BlockPaletteSearchBox.Clear();
        BlockPaletteTitle.Text = category switch { "terrain" => "Nature", "wool" => "Wool", "color" => "Color Blocks", "custom" => "Custom Blocks", _ => "Concrete" };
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
        var blocks = _blocks.Where(block => block.Category == _activeCategory && !block.IsDeleted).ToList();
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
                var wrapper = new Grid { Width = 56, Height = 58, Margin = new Thickness(2), Tag = block.Name };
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
                if (block.IsCustom)
                {
                    var renameItem = new MenuItem { Header = "Rename" };
                    renameItem.Click += (_, _) => RenameCustomBlock(block.Id);
                    context.Items.Add(renameItem);
                    var editItem = new MenuItem { Header = "Edit texture" };
                    editItem.Click += (_, _) => EditCustomTextureBlock(block.Id);
                    context.Items.Add(editItem);
                    var duplicateItem = new MenuItem { Header = "Duplicate" };
                    duplicateItem.Click += (_, _) => DuplicateCustomTextureBlock(block.Id);
                    context.Items.Add(duplicateItem);
                    context.Items.Add(new Separator());
                    var deleteItem = new MenuItem { Header = "Delete custom block" };
                    deleteItem.Click += (_, _) => DeleteCustomBlock(block.Id);
                    context.Items.Add(deleteItem);
                }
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
        string search = BlockPaletteSearchBox.Text?.Trim() ?? string.Empty;
        foreach (var element in elements)
        {
            if (element is Grid wrapper && wrapper.Tag is string blockName &&
                (search.Length == 0 || blockName.Contains(search, StringComparison.OrdinalIgnoreCase)))
                BlockPaletteGrid.Children.Add(element);
        }

        var paletteBlocks = GetActivePaletteBlocks();
        int selectedIndex = paletteBlocks.FindIndex(b => b.Id == SelectedBlock.Id);
        if (selectedIndex >= 0) _activePaletteIndex = selectedIndex;
        else _activePaletteIndex = Math.Clamp(_activePaletteIndex, 0, Math.Max(0, paletteBlocks.Count - 1));
    }

    private BitmapSource CreateColorWheelBitmap()
    {
        const int size = 184;
        const double center = (size - 1) / 2.0;
        double radius = center - 1;
        byte[] pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - center, dy = y - center;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            int p = (y * size + x) * 4;
            if (distance > radius) { pixels[p + 3] = 0; continue; }
            double hue = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 360.0) % 360.0;
            Color c = HsvToColor(hue, Math.Clamp(distance / radius, 0, 1));
            pixels[p] = c.B; pixels[p + 1] = c.G; pixels[p + 2] = c.R; pixels[p + 3] = 255;
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Color HsvToColor(double hue, double saturation)
    {
        double chroma = saturation, h = hue / 60.0, x = chroma * (1 - Math.Abs(h % 2 - 1));
        (double r, double g, double b) = h switch
        {
            < 1 => (chroma, x, 0d), < 2 => (x, chroma, 0d), < 3 => (0d, chroma, x),
            < 4 => (0d, x, chroma), < 5 => (x, 0d, chroma), _ => (chroma, 0d, x)
        };
        double m = 1 - chroma;
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    private void ColorWheelImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pendingColorBlock is null) return;
        Point point = e.GetPosition(ColorWheelImage);
        double dx = point.X * 184 / Math.Max(1, ColorWheelImage.ActualWidth) - 91.5;
        double dy = point.Y * 184 / Math.Max(1, ColorWheelImage.ActualHeight) - 91.5;
        double distance = Math.Min(90, Math.Sqrt(dx * dx + dy * dy));
        double hue = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 360.0) % 360.0;
        _pendingBlockColor = HsvToColor(hue, distance / 90.0);
        UpdateColorSelectionPreview();
        e.Handled = true;
    }

    private void UpdateColorSelectionPreview()
    {
        ColorSelectionPreview.Background = new SolidColorBrush(_pendingBlockColor);
        ColorSelectionHex.Text = $"#{_pendingBlockColor.R:X2}{_pendingBlockColor.G:X2}{_pendingBlockColor.B:X2}";
    }

    private static BitmapSource TintColorBlockTexture(BitmapSource source, Color tint)
    {
        BitmapSource converted = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[16 * 16 * 4];
        converted.CopyPixels(pixels, 16 * 4, 0);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            // Modulate the existing texture channels directly; preserve its pixel detail and hue.
            pixels[i] = (byte)((pixels[i] * tint.B + 127) / 255);
            pixels[i + 1] = (byte)((pixels[i + 1] * tint.G + 127) / 255);
            pixels[i + 2] = (byte)((pixels[i + 2] * tint.R + 127) / 255);
        }
        var result = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
        result.Freeze();
        return result;
    }

    private void ApplyColorBlockTint(BlockDefinition block, Color tint)
    {
        if (block.Category != "color" || block.OriginalTopTexture is null ||
            block.OriginalSideTexture is null || block.OriginalBottomTexture is null) return;
        block.Color = tint;
        block.TopTexture = TintColorBlockTexture(block.OriginalTopTexture, tint);
        block.SideTexture = TintColorBlockTexture(block.OriginalSideTexture, tint);
        block.BottomTexture = TintColorBlockTexture(block.OriginalBottomTexture, tint);
        block.Texture = block.SideTexture;
    }

    private BlockDefinition CreateCustomColorBlock(BlockDefinition source, Color tint)
    {
        BlockDefinition template = _blocks.FirstOrDefault(block =>
            block.Id == source.ColorSourceId && block.Category == "color") ?? source;
        string hex = $"{tint.R:X2}{tint.G:X2}{tint.B:X2}";
        string id = $"custom_color_{template.Id}_{hex}";
        BlockDefinition? existing = _blocks.FirstOrDefault(block =>
            string.Equals(block.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.IsDeleted = false;
            ApplyColorBlockTint(existing, tint);
            return existing;
        }

        var custom = new BlockDefinition(id, $"{template.Name} #{hex}", "color", tint)
        {
            ColorSourceId = template.Id,
            IsCustom = true,
            OriginalTopTexture = template.OriginalTopTexture,
            OriginalSideTexture = template.OriginalSideTexture,
            OriginalBottomTexture = template.OriginalBottomTexture
        };
        ApplyColorBlockTint(custom, tint);
        _blocks.Add(custom);
        _voxels.RegisterBlock(custom);
        _blockLayerBases[custom.Id] = (_blocks.Count - 1) * 3;
        return custom;
    }

    private const string SolidColorSource = "solid";

    private BlockDefinition CreateSolidColorBlock(Color tint)
    {
        string hex = $"{tint.R:X2}{tint.G:X2}{tint.B:X2}";
        string id = $"custom_color_{SolidColorSource}_{hex}";
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id);
        if (block is null)
        {
            var white = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null,
                Enumerable.Repeat((byte)255, 16 * 16 * 4).ToArray(), 16 * 4);
            white.Freeze();
            block = new BlockDefinition(id, $"Color #{hex}", "color", tint)
            {
                ColorSourceId = SolidColorSource,
                IsCustom = true,
                OriginalTopTexture = white,
                OriginalSideTexture = white,
                OriginalBottomTexture = white
            };
            _blocks.Add(block);
            _voxels.RegisterBlock(block);
            _blockLayerBases[block.Id] = (_blocks.Count - 1) * 3;
        }
        block.IsDeleted = false;
        ApplyColorBlockTint(block, tint);
        return block;
    }

    private void SetMakerColorScreen(bool active)
    {
        Visibility others = active ? Visibility.Collapsed : Visibility.Visible;
        BlockPaletteBackButton.Visibility = others;
        BlockPaletteSearchBox.Visibility = others;
        BlockPaletteGrid.Visibility = others;
        BlockHomeScreen.Visibility = others;
        BlockPaletteScreen.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active) BlockPaletteTitle.Text = "Solid Color Block";
    }

    private void SubmitBlockColor_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingColorBlock is null) return;
        BlockDefinition customBlock = _isBuildingCustomBlock || _pendingColorBlock.ColorSourceId == SolidColorSource
            ? CreateSolidColorBlock(_pendingBlockColor)
            : CreateCustomColorBlock(_pendingColorBlock, _pendingBlockColor);
        _glAtlasRevision++;
        _paletteBlocksCache.Remove("color");
        _paletteElementCache.Remove("color");
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(customBlock.Id);
        RequestViewportRender();
        ShowStatus($"Created {customBlock.Name}. New placements will use this color.");
    }

    private void BlockPaletteSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BlockPaletteGrid is not null) PopulateBlockPalette();
    }

    private void RefreshCustomBlock(BlockDefinition block, string status)
    {
        _paletteBlocksCache.Remove("custom");
        _paletteElementCache.Remove("custom");
        _glAtlasRevision++;
        _activeCategory = "custom";
        BlockPaletteSearchBox.Clear();
        BlockHomeScreen.Visibility = Visibility.Collapsed;
        BlockPaletteScreen.Visibility = Visibility.Visible;
        BlockPaletteTitle.Text = "Custom Blocks";
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(block.Id);
        RequestViewportRender();
        ScheduleAutosave();
        ShowStatus(status);
    }

    private void RenameCustomBlock(string id)
    {
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (block is null) return;
        string? name = PromptForBlockName("Rename custom block", block.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        block.Name = name.Trim()[..Math.Min(32, name.Trim().Length)];
        RefreshCustomBlock(block, $"Renamed custom block to '{block.Name}'.");
    }

    private void EditCustomTextureBlock(string id)
    {
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (block is null || block.TopTexture is null || block.SideTexture is null || block.BottomTexture is null) return;
        var editor = new TextureMakerWindow(block.Name, block.TopTexture, block.SideTexture, block.BottomTexture) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is not TextureMakerResult result) return;
        block.Name = result.Name.Length > 32 ? result.Name[..32] : result.Name;
        block.TopTexture = block.OriginalTopTexture = result.Top;
        block.SideTexture = block.OriginalSideTexture = result.Middle;
        block.BottomTexture = block.OriginalBottomTexture = result.Bottom;
        block.Texture = result.Middle;
        RefreshCustomBlock(block, $"Updated custom block '{block.Name}'.");
    }

    private void DuplicateCustomTextureBlock(string id)
    {
        BlockDefinition? source = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (source is null || source.TopTexture is null || source.SideTexture is null || source.BottomTexture is null) return;
        string name = source.Name + " Copy";
        if (name.Length > 32) name = name[..32];
        BlockDefinition duplicate = AddCustomTextureBlock(
            "custom_texture_" + Guid.NewGuid().ToString("N"),
            name, source.TopTexture, source.SideTexture, source.BottomTexture);
        duplicate.CustomShapeVoxels = source.CustomShapeVoxels is null ? null : (bool[])source.CustomShapeVoxels.Clone();
        duplicate.CustomShapeMaterials = (byte[]?)source.CustomShapeMaterials?.Clone();
        duplicate.CustomShapeColorIds = source.CustomShapeColorIds;
        RefreshCustomBlock(duplicate, $"Duplicated '{source.Name}' as '{duplicate.Name}'.");
    }

    private string? PromptForBlockName(string title, string initialValue)
    {
        var dialog = new Window
        {
            Title = title,
            Owner = this,
            Width = 360,
            Height = 155,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White
        };
        var layout = new StackPanel { Margin = new Thickness(14) };
        var input = new TextBox { Text = initialValue, Padding = new Thickness(7), MaxLength = 32 };
        layout.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 7, 0), IsCancel = true };
        var accept = new Button { Content = "Rename", Padding = new Thickness(12, 5, 12, 5), IsDefault = true };
        accept.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        input.Focus();
        input.SelectAll();
        return dialog.ShowDialog() == true ? input.Text : null;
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
