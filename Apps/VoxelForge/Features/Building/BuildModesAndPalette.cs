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
        }
        if (leavingSelectionMode && _selectionDrag is null)
        {
            _selectionPickMode = 0;
        }

        CancelGhost();
        _curvePoints.Clear();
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
        UpdateModeButtons();
    }

    private void ApplyEditorModeLayout()
    {
        bool brushMode = _editorMode is "Vanilla" or "Drawing" or "Painting";
        SectionBrush.Visibility = brushMode ? Visibility.Visible : Visibility.Collapsed;
        SectionStructures.Visibility = _editorMode == "Structures" ? Visibility.Visible : Visibility.Collapsed;
        // The mode bar already says "Structure"; the dropdown would push the saved list down.
        EditorModeLabel.Visibility = EditorModeBox.Visibility =
            _editorMode == "Structures" ? Visibility.Collapsed : Visibility.Visible;
        ConnectedBlocksModePanel.Visibility = BuildModeRules.IsConnectedBlocksMode(_editorMode)
            ? Visibility.Visible : Visibility.Collapsed;
        DrawingOptionsPanel.Visibility = _brushMode == "Drawing" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectedBlockShortcut_Click(object sender, RoutedEventArgs e)
    {
        OpenMenuSection("blocks");
        if (_isBuildingCustomBlock)
        {
            SetMakerColorScreen(true);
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
        bool selectionToolWasActive = IsSelectionToolActive();
        bool attributesWereActive = _activeTab == "attributes";
        // Panels first: which one the request belongs to, before it is folded into a left page.
        if (section is "blocks")
        {
            OpenPanel(menu: false);
            ShowSideTab(tools: false);
        }
        else if (section is "modes" or "brush" or "selection" or "structures")
        {
            OpenPanel(menu: false);
            ShowSideTab(tools: true);
        }
        else if (section != "menu" && _editorStateInitialized) OpenPanel(menu: true);
        section = ShellRules.VisiblePage(section, _panels.Menu);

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
        SectionWaypoints.Visibility = section == "waypoints" ? Visibility.Visible : Visibility.Collapsed;
        SectionAttributes.Visibility = section == "attributes" ? Visibility.Visible : Visibility.Collapsed;
        SectionSettings.Visibility = section == "settings" ? Visibility.Visible : Visibility.Collapsed;
        SectionWorlds.Visibility = section == "worlds" || section == "export" ? Visibility.Visible : Visibility.Collapsed;
        SectionKeybinds.Visibility = section == "keybinds" ? Visibility.Visible : Visibility.Collapsed;
        BackMenuButton.Visibility = section == "menu" ? Visibility.Collapsed : Visibility.Visible;
        BackMenuButton.Content = "Back";
        PaneTitle.Text = section switch
        {
            "menu" => "Menu",
            "maker" => "3D Maker",
            "waypoints" => "Points",
            "attributes" => "Light",
            "settings" => "Settings",
            "worlds" or "export" => "Worlds",
            "keybinds" => "Keys",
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
        // One toggle: "Walk" while flying, "Fly" while walking; both while the menu pauses walking.
        bool firstPerson = _buildViewMode == BuildViewMode.FirstPerson;
        SpectateBuildModeButton.Visibility = firstPerson ? Visibility.Visible : Visibility.Collapsed;
        FirstPersonBuildModeButton.Visibility = !firstPerson || _interactiveMenuOpen
            ? Visibility.Visible : Visibility.Collapsed;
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
        UpdatePinButton();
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
            ShowStatus("No 3D blocks here");
            return;
        }
        ShowCategory(category);
    }

    private void ShowCategory(string category)
    {
        _activeCategory = category;
        BlockPaletteSearchBox.Clear();
        BlockPaletteTitle.Text = category switch { "terrain" => "Nature", "wool" => "Wool", "color" => "Colors", "custom" => "Mine", _ => "Concrete" };
        BlockHomeScreen.Visibility = Visibility.Collapsed;
        BlockPaletteScreen.Visibility = Visibility.Visible;
        PopulateBlockPalette();
        UpdateColorPicker();
        SetCategoryTab(category);
    }

    private string _categoryTab = "fav";

    private void SetCategoryTab(string tag)
    {
        _categoryTab = tag;
        ShowSideTab(tools: false);
    }

    private void QuickTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        bool recent = button.Tag as string == "recent";
        FavoriteBlocksPanel.Visibility = recent ? Visibility.Collapsed : Visibility.Visible;
        RecentBlocksPanel.Visibility = recent ? Visibility.Visible : Visibility.Collapsed;
        BackToCategories_Click(sender, e);
        SetCategoryTab(recent ? "recent" : "fav");
    }

    private void BackToCategories_Click(object sender, RoutedEventArgs e)
    {
        BlockPaletteScreen.Visibility = Visibility.Collapsed;
        BlockHomeScreen.Visibility = Visibility.Visible;
        UpdateColorPicker();
    }

    private List<BlockDefinition> GetActivePaletteBlocks()
    {
        if (_paletteBlocksCache.TryGetValue(_activeCategory, out var cached)) return cached;
        var blocks = _blocks.Where(block => block.Category == _activeCategory && !block.IsDeleted && !block.IsHidden).ToList();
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
                Button select = CreateBlockTile(block);
                var context = new ContextMenu();
                var favoriteItem = new MenuItem();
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
                    var deleteItem = new MenuItem { Header = "Delete" };
                    deleteItem.Click += (_, _) => DeleteCustomBlock(block.Id);
                    context.Items.Add(deleteItem);
                }
                context.Opened += (_, _) => favoriteItem.Header = _favoriteIds.Contains(block.Id) ? "Unstar" : "Star";
                select.ContextMenu = context;
                elements.Add(select);
            }
            _paletteElementCache[_activeCategory] = elements;
        }

        BlockPaletteGrid.Children.Clear();
        string search = BlockPaletteSearchBox.Text?.Trim() ?? string.Empty;
        foreach (var element in elements)
        {
            if (element is Button { ToolTip: string blockName } &&
                (search.Length == 0 || blockName.Contains(search, StringComparison.OrdinalIgnoreCase)))
                BlockPaletteGrid.Children.Add(element);
        }

        var paletteBlocks = GetActivePaletteBlocks();
        int selectedIndex = paletteBlocks.FindIndex(b => b.Id == SelectedBlock.Id);
        if (selectedIndex >= 0) _activePaletteIndex = selectedIndex;
        else _activePaletteIndex = Math.Clamp(_activePaletteIndex, 0, Math.Max(0, paletteBlocks.Count - 1));
        HighlightBlockTiles();
    }

    /// <summary>A 96 px tile: texture above a short name.</summary>
    private Button CreateBlockTile(BlockDefinition block)
    {
        var content = new StackPanel();
        content.Children.Add(new Border { Width = 56, Height = 56, Background = PixelPreviewBrush(DisplayTexture(block)) });
        content.Children.Add(new TextBlock
        {
            Text = ShortBlockName(block.Name), FontSize = 15, Width = 90, Height = 44, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0)
        });
        var tile = new Button
        {
            Tag = block.Id, ToolTip = block.Name, Content = content,
            Width = 96, Height = 116, Padding = new Thickness(2), Margin = new Thickness(2)
        };
        tile.Click += PaletteBlock_Click;
        return tile;
    }

    private void HighlightBlockTiles()
    {
        foreach (Panel panel in new Panel[] { BlockPaletteGrid, FavoriteBlocksPanel, RecentBlocksPanel })
            foreach (Button tile in panel.Children.OfType<Button>())
                Ui.SetSelected(tile, tile.Tag as string == SelectedBlock.Id);
    }

}
