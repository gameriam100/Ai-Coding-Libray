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
        string nextMode = BuildModeRules.NormalizeEditorMode(mode);
        string nextBrushMode = BuildModeRules.GetBrushMode(nextMode);
        bool selectionModeChanged = _selectionModeEnabled != BuildModeRules.IsSelectionMode(nextMode);
        bool selectionToolChanged = BuildModeRules.UsesRegionSelection(_editorMode) !=
            BuildModeRules.UsesRegionSelection(nextMode);
        bool leavingSelectionMode = _selectionModeEnabled && !BuildModeRules.IsSelectionMode(nextMode);
        bool enteringSelectionMode = !_selectionModeEnabled && BuildModeRules.IsSelectionMode(nextMode);
        if ((_editorMode != nextMode || _brushMode != nextBrushMode) &&
            (_leftDragging || _rightDragging || _strokeActive || _selectionDrag is not null ||
             _smallPlaceStrokeCells.Count > 0))
            FinalizePointerInteractions(preserveDrawingAxis: true);

        _editorMode = nextMode;
        _brushMode = nextBrushMode;
        _selectionModeEnabled = BuildModeRules.IsSelectionMode(nextMode);
        _connectedBlocks = BuildModeRules.IsConnectedBlocksMode(nextMode);
        if (enteringSelectionMode)
        {
            _selectionA = null;
            _selectionB = null;
            _selectionPickMode = 0;
            UpdateSelectionInfo();
            UpdateSelectionPickBanner();
        }
        if (leavingSelectionMode && _selectionDrag is null)
        {
            _selectionPickMode = 0;
            UpdateSelectionPickBanner();
        }

        SyncEditorModeControls(updateEditorMode: updateControl);
        if ((selectionModeChanged || selectionToolChanged) && _editorStateInitialized)
            UpdateSelectionVisual();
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

        }
        finally
        {
            _suppressUiEvents = previousSuppression;
        }

        ApplyEditorModeLayout();
        ApplySelectionModeLayout();
    }

    private void ApplyEditorModeLayout()
    {
        bool brushMode = _editorMode is "Vanilla" or "Drawing" or "Painting";
        SectionBrush.Visibility = brushMode ? Visibility.Visible : Visibility.Collapsed;
        SectionStructures.Visibility = _editorMode == "Structures" ? Visibility.Visible : Visibility.Collapsed;
        ConnectedBlocksModePanel.Visibility = BuildModeRules.IsConnectedBlocksMode(_editorMode)
            ? Visibility.Visible : Visibility.Collapsed;
        DrawingOptionsPanel.Visibility = _brushMode == "Drawing" ? Visibility.Visible : Visibility.Collapsed;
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

    private bool IsSelectionToolActive() =>
        BuildModeRules.UsesRegionSelection(_editorMode) || _selectionDrag is not null;

    private bool IsConnectedBlockTarget(HitInfo? hit) =>
        BuildModeRules.IsConnectedBlocksMode(_editorMode) &&
        BuildInteractionRules.ShouldUseConnectedBlockAction(
            true, hit?.IsFloor ?? true,
            hit is not null && _voxels.ContainsKey(hit.Cell));

    private void OpenMenuSection(string section)
    {
        if (_isGeneratingVolume && section != "generate")
            return;
        bool selectionToolWasActive = IsSelectionToolActive();
        bool attributesWereActive = _activeTab == "attributes";
        if (section == "brush") section = "modes";
        if (section == "selection")
        {
            SetEditorMode("Selection", updateControl: true, save: true);
            section = "modes";
        }
        if (section == "structures")
        {
            SetEditorMode("Structures", updateControl: true, save: false);
            section = "modes";
        }

        // Blocks and Build live in the right sidebar, so they never replace the left page.
        if (section is "blocks" or "modes")
        {
            if (section == "blocks" && _isBuildingCustomBlock) SetMakerColorScreen(true);
            section = _isBuildingCustomBlock ? "maker" : "menu";
        }

        _activeTab = section;
        SyncEditorModeControls(updateEditorMode: true); // the Build sidebar is always visible
        SectionMenu.Visibility = section == "menu" ? Visibility.Visible : Visibility.Collapsed;
        SectionMaker.Visibility = section == "maker" ? Visibility.Visible : Visibility.Collapsed;
        SectionGenerate.Visibility = section == "generate" ? Visibility.Visible : Visibility.Collapsed;
        SectionWaypoints.Visibility = section == "waypoints" ? Visibility.Visible : Visibility.Collapsed;
        SectionAttributes.Visibility = section == "attributes" ? Visibility.Visible : Visibility.Collapsed;
        SectionSettings.Visibility = section == "settings" ? Visibility.Visible : Visibility.Collapsed;
        SectionWorlds.Visibility = section == "worlds" || section == "export" ? Visibility.Visible : Visibility.Collapsed;
        SectionKeybinds.Visibility = section == "keybinds" ? Visibility.Visible : Visibility.Collapsed;
        BackMenuButton.Visibility = section == "menu" ? Visibility.Collapsed : Visibility.Visible;
        BackMenuButton.Content = "‹";
        PaneTitle.Text = section switch
        {
            "menu" => "Menu",
            "maker" => "3D Maker",
            "generate" => "Generate Volume",
            "waypoints" => "Waypoints",
            "attributes" => "Attributes",
            "settings" => "Settings",
            "worlds" or "export" => "Worlds",
            "keybinds" => "Keybinds",
            _ => "Menu"
        };
        if (section == "settings")
        {
            if (_activeSettingsPage == "menu") ShowSettingsMenu();
            else ShowSettingsPage(_activeSettingsPage);
        }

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
        SaveUserSettings();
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

    private void UpdateBuildViewModeControls()
    {
        bool firstPerson = _buildViewMode == BuildViewMode.FirstPerson;
        if (SpectateBuildModeButton is not null)
        {
            SpectateBuildModeButton.Content = firstPerson ? "◉ Spectate" : "✓ Spectate";
            SpectateBuildModeButton.Background = firstPerson
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(219, 234, 254));
        }

        if (FirstPersonBuildModeButton is not null)
        {
            FirstPersonBuildModeButton.Content = firstPerson
                ? "▶ Resume First-Person"
                : "▶ First-Person";
            FirstPersonBuildModeButton.Background = firstPerson
                ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
                : Brushes.White;
            FirstPersonBuildModeButton.Foreground = firstPerson ? Brushes.White : new SolidColorBrush(Color.FromRgb(37, 99, 235));
        }
    }

    private void SpectateBuildMode_Click(object sender, RoutedEventArgs e)
    {
        if (_buildViewMode == BuildViewMode.FirstPerson)
            ExitInteractiveMode();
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

    private void QuickTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        bool recent = button.Tag as string == "recent";
        FavoriteBlocksPanel.Visibility = recent ? Visibility.Collapsed : Visibility.Visible;
        RecentBlocksPanel.Visibility = recent ? Visibility.Visible : Visibility.Collapsed;
        BackToCategories_Click(sender, e);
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
                var wrapper = new Grid { Width = 58, Height = 60, Margin = new Thickness(2), Tag = block.Name };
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

}
