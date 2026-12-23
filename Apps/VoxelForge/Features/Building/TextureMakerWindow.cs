using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace VoxelForge.Native;

internal sealed record TextureMakerResult(string Name, BitmapSource Top, BitmapSource Middle, BitmapSource Bottom);

internal sealed partial class TextureMakerWindow : Window
{
    private const int CanvasSize = 32;
    private readonly byte[][] _faces = [CreateBlank(), CreateBlank(), CreateBlank()];
    private readonly string[] _faceNames = ["Top", "Sides", "Bottom"];
    private readonly Button[] _faceButtons = new Button[3];
    private readonly Image _canvas = new();
    private readonly TextBox _nameBox = new() { Text = "New Block", MinWidth = 180 };
    private readonly ComboBox _modeBox = new() { MinWidth = 190 };
    private readonly Stack<byte[][]> _undo = new();
    private readonly Stack<byte[][]> _redo = new();
    private readonly Image _colorWheel = new();
    private readonly Border _colorPreview = new();
    private readonly Rectangle _cursorPreview = new();
    private int _faceIndex;
    private string _tool = "Pencil";
    private Color _color = Color.FromRgb(32, 32, 32);
    private bool _drawing;
    private int _brushSize = 1;
    private (int X, int Y)? _lastPoint;

    public TextureMakerResult? Result { get; private set; }

    public TextureMakerWindow(string? blockName = null, BitmapSource? topTexture = null, BitmapSource? sideTexture = null, BitmapSource? bottomTexture = null)
    {
        Title = "VoxelForge · Texture Maker";
        Width = 900;
        Height = 790;
        MinWidth = 820;
        MinHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
        ResizeMode = ResizeMode.CanResize;
        Focusable = true;
        PreviewKeyDown += Window_PreviewKeyDown;
        Loaded += (_, _) => Focus();
        ToolTipService.SetInitialShowDelay(this, 100);
        ToolTipService.SetBetweenShowDelay(this, 50);
        ToolTipService.SetShowDuration(this, 12000);

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;

        var heading = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };
        var headingTitle = new TextBlock
        {
            Text = "TEXTURE MAKER",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = Brush("#172033"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 18, 0)
        };
        DockPanel.SetDock(headingTitle, Dock.Left);
        heading.Children.Add(headingTitle);
        var modePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        modePanel.Children.Add(new TextBlock { Text = "Texture layout", VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#475569"), Margin = new Thickness(0, 0, 6, 0) });
        _modeBox.MinWidth = 210;
        _modeBox.Items.Add("One texture for all faces");
        _modeBox.Items.Add("Separate top, sides & bottom");
        _modeBox.Items.Add("Top + shared sides");
        _modeBox.SelectedIndex = topTexture is not null || sideTexture is not null || bottomTexture is not null ? 1 : 0;
        _modeBox.SelectionChanged += (_, _) => HandleModeChanged();
        modePanel.Children.Add(_modeBox);
        DockPanel.SetDock(modePanel, Dock.Right);
        heading.Children.Add(modePanel);
        var namePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        namePanel.Children.Add(new TextBlock { Text = "Block name", VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#475569"), Margin = new Thickness(0, 0, 6, 0) });
        namePanel.Children.Add(_nameBox);
        heading.Children.Add(namePanel);
        root.Children.Add(heading);

        var editor = new Grid { Margin = new Thickness(0, 14, 0, 14) };
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(232) });
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(editor, 1);
        root.Children.Add(editor);

        var sidebar = new Border
        {
            Background = Brush("#202020"),
            BorderBrush = Brush("#303030"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7),
            Margin = new Thickness(0, 0, 14, 0)
        };
        Grid.SetColumn(sidebar, 0);
        editor.Children.Add(sidebar);
        var sideScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        sidebar.Child = sideScroll;
        var sideContent = new StackPanel { Orientation = Orientation.Vertical };
        sideScroll.Content = sideContent;

        sideContent.Children.Add(SidebarHeading("TEXTURES"));
        var faces = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        for (int i = 0; i < 3; i++)
        {
            int index = i;
            var button = new Button { Content = _faceNames[i], Padding = new Thickness(8, 7, 8, 7), Margin = new Thickness(0, 0, 5, 5), MinWidth = 76 };
            button.Click += (_, _) => SelectFace(index);
            _faceButtons[i] = button;
            faces.Children.Add(button);
        }
        sideContent.Children.Add(faces);

        sideContent.Children.Add(SidebarHeading("TOOLS"));
        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var tool in new[] { ("Pencil", "✎", "P"), ("Eraser", "▰", "E"), ("Fill", "▱", "G"), ("Picker", "◉", "I") })
        {
            var button = new Button { Content = tool.Item2, FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 20, Width = 48, Height = 43, Padding = new Thickness(0), Margin = new Thickness(0, 0, 7, 7), Tag = tool.Item1, ToolTip = tool.Item1 + "  ·  " + tool.Item3, Background = Brush("#292929"), Foreground = Brush("#E6E6E6"), BorderBrush = Brush("#505050"), BorderThickness = new Thickness(1.5) };
            ToolTipService.SetInitialShowDelay(button, 100);
            ToolTipService.SetBetweenShowDelay(button, 50);
            ToolTipService.SetShowDuration(button, 12000);
            button.Click += (_, _) => { _tool = tool.Item1; UpdateToolButtons(tools); };
            tools.Children.Add(button);
        }
        sideContent.Children.Add(tools);

        sideContent.Children.Add(SidebarHeading("COLOR"));
        _colorPreview.Width = 190;
        _colorPreview.Height = 36;
        _colorPreview.Background = new SolidColorBrush(_color);
        _colorPreview.BorderBrush = Brush("#707070");
        _colorPreview.BorderThickness = new Thickness(2);
        _colorPreview.CornerRadius = new CornerRadius(3);
        _colorPreview.Cursor = Cursors.Hand;
        _colorPreview.ToolTip = "Click to open color wheel";
        _colorPreview.MouseLeftButtonDown += (_, e) =>
        {
            _colorWheel.Visibility = _colorWheel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            e.Handled = true;
        };
        sideContent.Children.Add(_colorPreview);
        _colorWheel.Width = 168;
        _colorWheel.Height = 168;
        _colorWheel.Source = CreateColorWheel(168);
        _colorWheel.Cursor = Cursors.Cross;
        _colorWheel.Visibility = Visibility.Collapsed;
        _colorWheel.MouseLeftButtonDown += ColorWheel_MouseDown;
        _colorWheel.MouseMove += ColorWheel_MouseMove;
        _colorWheel.MouseLeftButtonUp += (_, _) => _colorWheel.ReleaseMouseCapture();
        sideContent.Children.Add(_colorWheel);
        var swatches = new WrapPanel { Margin = new Thickness(0, 5, 0, 10) };
        foreach (string hex in new[] { "#000000", "#FFFFFF", "#FF0000", "#00C832", "#0000FF", "#FFFF00", "#FF00CC", "#00DDEB", "#FF8800", "#8B20E8" })
        {
            var swatch = new Button { Width = 27, Height = 27, MinWidth = 27, Padding = new Thickness(0), Margin = new Thickness(2), Background = Brush(hex), Tag = hex, ToolTip = hex };
            swatch.Click += (_, _) => SetColor((Color)ColorConverter.ConvertFromString(hex)!);
            swatches.Children.Add(swatch);
        }
        sideContent.Children.Add(swatches);

        sideContent.Children.Add(SidebarHeading("BRUSH SIZE"));
        var sizes = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (int size in new[] { 1, 2, 3, 4, 6, 8 })
        {
            var button = new Button { Content = size.ToString(), Padding = new Thickness(6, 5, 6, 5), Margin = new Thickness(0, 0, 5, 5), MinWidth = 32, Tag = size, Background = Brush("#292929"), Foreground = Brush("#E6E6E6"), BorderBrush = Brush("#404040"), ToolTip = "Brush size " + size };
            button.Click += (_, _) => { _brushSize = size; UpdateBrushButtons(sizes); };
            sizes.Children.Add(button);
        }
        sideContent.Children.Add(sizes);
        sideContent.Children.Add(SidebarHeading("ACTIONS"));
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        foreach (var action in new[] { ("Undo", "↶", "Ctrl+Z"), ("Redo", "↷", "Ctrl+Y"), ("Clear", "▤", "Delete") })
        {
            var button = new Button { Content = action.Item2, FontSize = 18, FontFamily = new FontFamily("Segoe UI Symbol"), Width = 39, Height = 37, Padding = new Thickness(0), Margin = new Thickness(0, 0, 5, 5), Background = Brush("#292929"), Foreground = Brush("#E6E6E6"), BorderBrush = Brush("#404040"), ToolTip = action.Item1 + " (" + action.Item3 + ")" };
            button.Click += (_, _) => RunAction(action.Item1);
            actions.Children.Add(button);
        }
        sideContent.Children.Add(actions);

        var canvasArea = new Grid { Background = Brush("#1C1C1C") };
        Grid.SetColumn(canvasArea, 1);
        editor.Children.Add(canvasArea);
        var canvasHost = new Border
        {
            Background = Brush("#E1E7EE"),
            BorderBrush = Brush("#94A3B8"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        canvasArea.Children.Add(canvasHost);
        _canvas.Width = 512;
        _canvas.Height = 512;
        _canvas.Stretch = Stretch.Fill;
        RenderOptions.SetBitmapScalingMode(_canvas, BitmapScalingMode.NearestNeighbor);
        _canvas.MouseLeftButtonDown += Canvas_MouseDown;
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseMove += UpdateCursorPreview;
        _canvas.MouseLeftButtonUp += Canvas_MouseUp;
        var drawingSurface = new Grid { Width = 512, Height = 512, ClipToBounds = true };
        drawingSurface.Children.Add(_canvas);
        var gridOverlay = new Canvas { Width = 512, Height = 512, IsHitTestVisible = false };
        _cursorPreview.Width = 16;
        _cursorPreview.Height = 16;
        _cursorPreview.Stroke = Brush("#00A6FF");
        _cursorPreview.StrokeThickness = 2;
        _cursorPreview.Fill = new SolidColorBrush(Color.FromArgb(45, 0, 166, 255));
        _cursorPreview.Visibility = Visibility.Collapsed;
        _canvas.MouseLeave += (_, _) => _cursorPreview.Visibility = Visibility.Collapsed;
        for (int i = 0; i <= CanvasSize; i++)
        {
            double p = i * 16;
            gridOverlay.Children.Add(new Line { X1 = p, Y1 = 0, X2 = p, Y2 = 512, Stroke = Brush("#55000000"), StrokeThickness = 1 });
            gridOverlay.Children.Add(new Line { X1 = 0, Y1 = p, X2 = 512, Y2 = p, Stroke = Brush("#55000000"), StrokeThickness = 1 });
        }
        gridOverlay.Children.Add(_cursorPreview);
        drawingSurface.Children.Add(gridOverlay);
        canvasHost.Child = drawingSurface;

        var footer = new DockPanel { LastChildFill = false };
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        var note = new TextBlock
        {
            Text = "32×32 pixel editor · Sides texture is used on all four vertical block faces.",
            Foreground = Brush("#64748B"),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(note, Dock.Left);
        footer.Children.Add(note);
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0) };
        cancel.Click += (_, _) => { DialogResult = false; };
        DockPanel.SetDock(cancel, Dock.Right);
        footer.Children.Add(cancel);
        var save = new Button { Content = "Create block", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0), Background = Brush("#2563EB"), Foreground = Brushes.White };
        save.Click += (_, _) => SaveResult();
        DockPanel.SetDock(save, Dock.Right);
        footer.Children.Add(save);

        if (!string.IsNullOrWhiteSpace(blockName)) _nameBox.Text = blockName;
        if (topTexture is not null) _faces[0] = ExpandTextureTo32(topTexture);
        if (sideTexture is not null) _faces[1] = ExpandTextureTo32(sideTexture);
        if (bottomTexture is not null) _faces[2] = ExpandTextureTo32(bottomTexture);
        SynchronizeSharedTextures();
        RefreshCanvas();
        UpdateFaceButtons();
        UpdateToolButtons(tools);
        UpdateBrushButtons(sizes);
    }

}
