using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace VoxelForge.Native;

/// <summary>Panels, bars, UI size and the small overlays over the GL window.</summary>
public partial class MainWindow
{
    private PanelState _panels = ShellRules.WideDefault;
    private bool _narrowShell;
    private bool _sideShowsTools;
    private bool _tapBreaks;
    private string _uiSize = "";
    private bool _showFps;
    private bool _showDiagnosticsBox;
    private Popup? _fpsPopup;
    private Popup? _statusPopup;
    private readonly TextBlock _fpsText = new() { Text = "\u2014" };
    private readonly TextBlock _statusPopupText = new();

    private static readonly bool TouchDigitizer = (GetSystemMetrics(94) & 0x01) != 0;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private double UiScale => ShellRules.UiScale(_uiSize, TouchDigitizer);
    private bool EditorUiShown => GuiPanel.Visibility == Visibility.Visible;

    private bool IsChromeFocusWithin => GuiPanel.IsKeyboardFocusWithin || MenuPanel.IsKeyboardFocusWithin ||
        SidePanel.IsKeyboardFocusWithin || BottomBar.IsKeyboardFocusWithin;

    private void BuildCredits()
    {
        foreach (Credit credit in Credits.Contributors.Concat(Credits.Thanks))
        {
            var name = new TextBlock
            {
                Text = credit.Name, FontSize = 17, FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 8, 3, 0)
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var line = new TextBlock { Text = credit.Line, FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 0, 3, 0) };
            line.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            SettingsAttributionSection.Children.Add(name);
            SettingsAttributionSection.Children.Add(line);
        }
    }

    private void ApplyUiScale()
    {
        double scale = UiScale;
        foreach (FrameworkElement element in new FrameworkElement[] { GuiPanel, MenuPanel, SidePanel, BottomBar })
            element.LayoutTransform = new ScaleTransform(scale, scale);
        UpdateShellForSize();
    }

    private double ShellWidth => ActualWidth > 0 ? ActualWidth : Width;
    private bool OnePanelOnly => ShellRules.OneAtATime(ClientWidth, UiScale);

    /// <summary>The window without its borders: what the panels and the view share.</summary>
    private double ClientWidth
    {
        get
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            return handle != IntPtr.Zero && GetClientRect(handle, out ClientRect area) && area.Right > 0
                ? area.Right / VisualTreeHelper.GetDpi(this).DpiScaleX
                : ShellWidth;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out ClientRect area);

    /// <summary>Called when the window or the UI size changes.</summary>
    private void UpdateShellForSize()
    {
        double width = ShellWidth;
        bool narrow = ShellRules.IsNarrow(width, UiScale);
        _panels = ShellRules.Resize(_panels, _narrowShell, narrow);
        _narrowShell = narrow;
        if (_panels is { Menu: true, Blocks: true } && OnePanelOnly) _panels = _panels with { Menu = false };

        // Very narrow: the top bar keeps its icons and drops the words.
        bool compact = width / UiScale < 940;
        UndoButton.Content = compact ? null : "Undo";
        RedoButton.Content = compact ? null : "Redo";
        MenuPanelButton.Content = compact ? null : "Menu";
        BlocksPanelButton.Content = compact ? null : "Blocks";
        SelectedBlockLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        UpdatePinButton();

        // Narrower still: these three drop their words so the bottom bar stays at two rows.
        bool shortBar = width / UiScale < 640;
        foreach (var (button, label, wide) in new[] { (RotateButton, "Rotate", 112), (FlipButton, "Flip", 92), (PickButton, "Pick", 100) })
        {
            button.Content = shortBar ? null : label;
            button.Width = shortBar ? 56 : wide;
        }
        ApplyShell();
    }

    private void ApplyShell()
    {
        bool shown = EditorUiShown;
        BottomBar.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        // Without the bar nothing would show that Pick is armed.
        if (!shown) SetPickArmed(false);
        MenuPanel.Visibility = shown && _panels.Menu ? Visibility.Visible : Visibility.Collapsed;
        SidePanel.Visibility = shown && _panels.Blocks ? Visibility.Visible : Visibility.Collapsed;
        SizePanels();
        Ui.SetSelected(MenuPanelButton, _panels.Menu);
        Ui.SetSelected(BlocksPanelButton, _panels.Blocks);
        if (_editorStateInitialized && ShellRules.VisiblePage(_activeTab, _panels.Menu) != _activeTab)
            OpenMenuSection("menu");
        if (!IsLoaded) return;
        UpdateLayout();
        UpdateNativeRendererBounds();
        RefreshOverlays();
    }

    /// <summary>Narrow panels stack icon over word, so two words still fit side by side.</summary>
    private void SizePanels()
    {
        (double menu, double blocks) = ShellRules.PanelWidths(ClientWidth, UiScale, _panels);
        MenuPanel.Width = menu;
        SidePanel.Width = blocks;
        foreach (Button tab in BlockTabs.Children.OfType<Button>()) Ui.SetStacked(tab, blocks < 430);
        foreach (var grid in new[] { SectionMenu, SettingsCategoryMenu }.SelectMany(panel => panel.Children.OfType<UniformGrid>()))
        foreach (Button tile in grid.Children.OfType<Button>()) Ui.SetStacked(tile, menu < 360);
    }

    private void OpenPanel(bool menu)
    {
        _panels = ShellRules.Open(_panels, menu, OnePanelOnly);
        ApplyShell();
    }

    private void TogglePanel(bool menu)
    {
        _panels = ShellRules.Toggle(_panels, menu, OnePanelOnly);
        ApplyShell();
    }

    private void MenuPanelButton_Click(object sender, RoutedEventArgs e) => TogglePanel(menu: true);
    private void BlocksPanelButton_Click(object sender, RoutedEventArgs e) => TogglePanel(menu: false);

    private void ToolsTile_Click(object sender, RoutedEventArgs e)
    {
        OpenPanel(menu: false);
        ShowSideTab(tools: true);
    }

    private void ShowSideTab(bool tools)
    {
        _sideShowsTools = tools;
        BlocksScroll.Visibility = tools ? Visibility.Collapsed : Visibility.Visible;
        ToolsScroll.Visibility = tools ? Visibility.Visible : Visibility.Collapsed;
        foreach (Button tab in BlockTabs.Children.OfType<Button>())
            Ui.SetSelected(tab, tools ? tab == ToolsTabButton : tab.Tag as string == _categoryTab);
    }

    private void BuildMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string choice }) return;
        _tapBreaks = choice == "Break";
        SetPickArmed(false);
        string mode = choice switch
        {
            "Paint" => "Painting",
            "Select" => "Selection",
            "Structure" => "Structures",
            // Drawing and Connected Blocks are ways of placing and breaking: keep them.
            _ => _editorMode is "Drawing" or "Connected Blocks" ? _editorMode : "Vanilla"
        };
        VolumeGenerationPanel.Visibility = Visibility.Collapsed;
        if (mode != _editorMode) SetEditorMode(mode, updateControl: true, save: true);
        else UpdateModeButtons();
        if (choice is "Select" or "Structure")
        {
            OpenPanel(menu: false);
            ShowSideTab(tools: true);
        }
        else ShowSideTab(tools: false);
    }

    private void UpdateModeButtons()
    {
        bool placing = _editorMode is "Vanilla" or "Drawing" or "Connected Blocks";
        Ui.SetSelected(PlaceModeButton, placing && !_tapBreaks);
        Ui.SetSelected(BreakModeButton, placing && _tapBreaks);
        Ui.SetSelected(PaintModeButton, _editorMode == "Painting");
        Ui.SetSelected(SelectModeButton, _editorMode == "Selection");
        Ui.SetSelected(StructureModeButton, _editorMode == "Structures");
        UpdateTouchHudModeButton();
    }

    private void RotateButton_Click(object sender, RoutedEventArgs e) => RotatePlacement();
    private void FlipButton_Click(object sender, RoutedEventArgs e) => FlipPlacement();

    private void UpdatePinButton()
    {
        Ui.SetIcon(PinButton, _isPinned ? "\uE840" : "\uE718");
        PinButton.Content = ActualWidth > 0 && ActualWidth / UiScale < 940 ? null : "Pin";
        Ui.SetSelected(PinButton, _isPinned);
    }

    private void UiSize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || UiSizeBox.SelectedItem is not ComboBoxItem item) return;
        _uiSize = ShellRules.NormalizeUiSize(item.Tag?.ToString());
        bool menuOpen = _panels.Menu;
        ApplyUiScale();
        // The size is picked in the menu: a bigger UI closes the other panel, not this page.
        if (menuOpen) OpenPanel(menu: true);
        SaveUserSettings();
    }

    private void HudOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _showFps = ShowFpsBox.IsChecked == true;
        _showDiagnosticsBox = ShowDiagnosticsBox.IsChecked == true;
        ApplyHudOptions();
        SaveUserSettings();
    }

    private void ApplyHudOptions()
    {
        _diagnosticsHudOverlay.Shown = _showDiagnosticsBox;
        if (_showDiagnosticsBox) UpdateDiagnosticsHudOverlayBounds();
        RefreshOverlays();
    }

    private static Popup CreateOverlayPopup(UIElement target) => new()
    {
        PlacementTarget = target,
        Placement = PlacementMode.Relative,
        AllowsTransparency = true,
        Focusable = false
    };

    private void ApplyTheme(string? theme)
    {
        _theme = ThemePalette.Normalize(theme);
        if (AppTheme.Current == _theme) return;
        AppTheme.Apply(_theme);
        // Popups are trees of their own and miss the change: build them again.
        foreach (Popup? popup in new[] { _fpsPopup, _statusPopup, _padPopup, _actionPopup })
        {
            if (popup is null) continue;
            popup.IsOpen = false;
            if (popup.Child is Border border) border.Child = null;
        }
        _fpsPopup = _statusPopup = _padPopup = _actionPopup = null;
        _hudModeButton = null;
        RefreshOverlays();
    }

    private Popup CreateLabelPopup(TextBlock text)
    {
        text.SetResourceReference(TextBlock.ForegroundProperty, "OverlayText");
        text.FontSize = 17;
        text.FontWeight = FontWeights.SemiBold;
        Popup popup = CreateOverlayPopup(OpenGlViewport);
        popup.IsHitTestVisible = false;
        var label = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5, 10, 5),
            Child = text
        };
        label.SetResourceReference(Border.BackgroundProperty, "OverlayBack");
        popup.Child = label;
        return popup;
    }

    /// <summary>A popup only follows its target when something about it changes.</summary>
    private static void PlacePopup(Popup popup, double x, double y)
    {
        popup.HorizontalOffset = x + 0.01;
        popup.HorizontalOffset = x;
        popup.VerticalOffset = y;
        popup.IsOpen = true;
    }

    /// <summary>Re-places everything that floats over the GL window.</summary>
    private void RefreshOverlays()
    {
        bool usable = IsLoaded && IsActive && WindowState != System.Windows.WindowState.Minimized &&
            OpenGlViewport.ActualWidth > 0;

        if (usable && _showFps)
        {
            _fpsPopup ??= CreateLabelPopup(_fpsText);
            PlacePopup(_fpsPopup, 8, 8);
        }
        else if (_fpsPopup is not null) _fpsPopup.IsOpen = false;

        // The top bar shows messages; without it they float over the view.
        if (usable && !EditorUiShown && StatusToast.Visibility == Visibility.Visible)
        {
            _statusPopup ??= CreateLabelPopup(_statusPopupText);
            _statusPopupText.Text = StatusToastText.Text;
            var child = (FrameworkElement)_statusPopup.Child;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            PlacePopup(_statusPopup, (OpenGlViewport.ActualWidth - child.DesiredSize.Width) / 2, 56);
        }
        else if (_statusPopup is not null) _statusPopup.IsOpen = false;

        RefreshTouchHud(usable);
        RefreshHotbar();
    }
}
