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

internal sealed class TextureMakerWindow : Window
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
        _modeBox.SelectedIndex = 0;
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

        if (topTexture is not null || sideTexture is not null || bottomTexture is not null)
            _modeBox.SelectedIndex = 1;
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

    private static TextBlock SidebarHeading(string text) => new()
    {
        Text = text,
        FontSize = 10,
        FontWeight = FontWeights.Bold,
        Foreground = Brush("#A3A3A3"),
        Margin = new Thickness(0, 5, 0, 5)
    };

    private static SolidColorBrush Brush(string hex) => new((Color)ColorConverter.ConvertFromString(hex)!);

    private static byte[] CreateBlank()
    {
        byte[] pixels = new byte[CanvasSize * CanvasSize * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
            pixels[i + 1] = 255;
            pixels[i + 2] = 255;
            pixels[i + 3] = 255;
        }
        return pixels;
    }

    private void SelectFace(int index)
    {
        if (!IsFaceVisible(index)) return;
        _faceIndex = index;
        UpdateFaceButtons();
        RefreshCanvas();
    }

    private bool IsFaceVisible(int index) => _modeBox.SelectedIndex switch
    {
        0 => index == 0,
        2 => index is 0 or 1,
        _ => index is >= 0 and < 3
    };

    private void HandleModeChanged()
    {
        if (_modeBox.SelectedIndex == 0)
        {
            _faceIndex = 0;
            CopyFaceToAll(0);
        }
        else if (_modeBox.SelectedIndex == 2)
        {
            if (_faceIndex == 2) _faceIndex = 1;
            _faces[2] = (byte[])_faces[1].Clone();
        }
        UpdateFaceButtons();
        RefreshCanvas();
    }

    private void UpdateFaceButtons()
    {
        for (int i = 0; i < _faceButtons.Length; i++)
        {
            _faceButtons[i].Visibility = IsFaceVisible(i) ? Visibility.Visible : Visibility.Collapsed;
            _faceButtons[i].Content = _modeBox.SelectedIndex == 0 ? "All faces" : _faceNames[i];
            bool active = i == _faceIndex;
            _faceButtons[i].Background = active ? Brush("#DBEAFE") : Brushes.White;
            _faceButtons[i].BorderBrush = active ? Brush("#2563EB") : Brush("#CBD5E1");
        }
    }

    private void UpdateToolButtons(Panel panel)
    {
        foreach (Button button in panel.Children.OfType<Button>().Where(button => button.Tag is string))
        {
            bool active = string.Equals(button.Tag?.ToString(), _tool, StringComparison.OrdinalIgnoreCase);
            button.Background = active ? Brush("#155E75") : Brush("#292929");
            button.Foreground = Brushes.White;
            button.BorderBrush = active ? Brush("#38BDF8") : Brush("#505050");
            button.BorderThickness = active ? new Thickness(3) : new Thickness(1.5);
            button.Effect = active ? new System.Windows.Media.Effects.DropShadowEffect { Color = Color.FromRgb(56, 189, 248), BlurRadius = 9, ShadowDepth = 0, Opacity = 0.85 } : null;
        }
    }

    private void UpdateBrushButtons(Panel panel)
    {
        foreach (Button button in panel.Children.OfType<Button>())
        {
            bool active = button.Tag is int size && size == _brushSize;
            button.Background = active ? Brush("#25445C") : Brush("#292929");
            button.Foreground = Brush("#E6E6E6");
            button.BorderBrush = active ? Brush("#4AA3DF") : Brush("#404040");
        }
    }

    private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _canvas.CaptureMouse();
        (int X, int Y)? point = GetPixel(e.GetPosition(_canvas));
        if (point is null) return;
        if (_tool == "Fill") { PushUndo(); Fill(point.Value.X, point.Value.Y); }
        else if (_tool == "Picker") Pick(point.Value.X, point.Value.Y);
        else
        {
            PushUndo();
            _drawing = true;
            _lastPoint = point;
            Paint(point.Value.X, point.Value.Y, _tool == "Eraser" ? null : _color);
        }
        RefreshCanvas();
        e.Handled = true;
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_drawing || e.LeftButton != MouseButtonState.Pressed) return;
        (int X, int Y)? point = GetPixel(e.GetPosition(_canvas));
        if (point is null) return;
        if (_lastPoint is { } last)
            DrawLine(last.X, last.Y, point.Value.X, point.Value.Y, _tool == "Eraser" ? null : _color);
        _lastPoint = point;
        RefreshCanvas();
    }

    private void UpdateCursorPreview(object sender, MouseEventArgs e)
    {
        var point = GetPixel(e.GetPosition(_canvas));
        if (point is null) { _cursorPreview.Visibility = Visibility.Collapsed; return; }
        double cell = _canvas.ActualWidth / CanvasSize;
        int origin = _brushSize / 2;
        int left = Math.Clamp(point.Value.X - origin, 0, CanvasSize - 1);
        int top = Math.Clamp(point.Value.Y - origin, 0, CanvasSize - 1);
        int width = Math.Min(_brushSize, CanvasSize - left);
        int height = Math.Min(_brushSize, CanvasSize - top);
        _cursorPreview.Width = width * cell;
        _cursorPreview.Height = height * cell;
        Canvas.SetLeft(_cursorPreview, left * cell);
        Canvas.SetTop(_cursorPreview, top * cell);
        _cursorPreview.Visibility = Visibility.Visible;
    }

    private void Canvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _drawing = false;
        _lastPoint = null;
        _canvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private (int X, int Y)? GetPixel(Point point)
    {
        if (_canvas.ActualWidth <= 0 || _canvas.ActualHeight <= 0) return null;
        int x = (int)(point.X / _canvas.ActualWidth * CanvasSize);
        int y = (int)(point.Y / _canvas.ActualHeight * CanvasSize);
        if ((uint)x >= CanvasSize || (uint)y >= CanvasSize) return null;
        return (x, y);
    }

    private void DrawLine(int x0, int y0, int x1, int y1, Color? color)
    {
        int dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1;
        int error = dx - dy;
        while (true)
        {
            Paint(x0, y0, color);
            if (x0 == x1 && y0 == y1) break;
            int twice = 2 * error;
            if (twice > -dy) { error -= dy; x0 += sx; }
            if (twice < dx) { error += dx; y0 += sy; }
        }
    }

    private void Paint(int x, int y, Color? color)
    {
        byte[] pixels = _faces[_faceIndex];
        int origin = _brushSize / 2;
        for (int py = 0; py < _brushSize; py++)
        for (int px = 0; px < _brushSize; px++)
        {
            int tx = x - origin + px, ty = y - origin + py;
            if ((uint)tx >= CanvasSize || (uint)ty >= CanvasSize) continue;
            int offset = (ty * CanvasSize + tx) * 4;
            pixels[offset] = color?.B ?? 0;
            pixels[offset + 1] = color?.G ?? 0;
            pixels[offset + 2] = color?.R ?? 0;
            pixels[offset + 3] = color?.A ?? 0;
        }
        SynchronizeSharedTextures();
    }

    private void Fill(int startX, int startY)
    {
        byte[] pixels = _faces[_faceIndex];
        int start = (startY * CanvasSize + startX) * 4;
        byte b = pixels[start], g = pixels[start + 1], r = pixels[start + 2], a = pixels[start + 3];
        byte[] target = [_color.B, _color.G, _color.R, _color.A];
        if (b == target[0] && g == target[1] && r == target[2] && a == target[3]) return;
        var queue = new Queue<(int X, int Y)>();
        queue.Enqueue((startX, startY));
        while (queue.Count > 0)
        {
            var item = queue.Dequeue();
            if ((uint)item.X >= CanvasSize || (uint)item.Y >= CanvasSize) continue;
            int offset = (item.Y * CanvasSize + item.X) * 4;
            if (pixels[offset] != b || pixels[offset + 1] != g || pixels[offset + 2] != r || pixels[offset + 3] != a) continue;
            pixels[offset] = target[0]; pixels[offset + 1] = target[1]; pixels[offset + 2] = target[2]; pixels[offset + 3] = target[3];
            queue.Enqueue((item.X + 1, item.Y)); queue.Enqueue((item.X - 1, item.Y));
            queue.Enqueue((item.X, item.Y + 1)); queue.Enqueue((item.X, item.Y - 1));
        }
        SynchronizeSharedTextures();
    }

    private void Pick(int x, int y)
    {
        byte[] pixels = _faces[_faceIndex];
        int offset = (y * CanvasSize + x) * 4;
        SetColor(Color.FromArgb(pixels[offset + 3], pixels[offset + 2], pixels[offset + 1], pixels[offset]));
    }

    private void SynchronizeSharedTextures()
    {
        if (_modeBox.SelectedIndex == 0)
            CopyFaceToAll(0);
        else if (_modeBox.SelectedIndex == 2)
            _faces[2] = (byte[])_faces[1].Clone();
    }

    private void CopyFaceToAll(int source)
    {
        for (int i = 0; i < _faces.Length; i++)
            if (i != source) _faces[i] = (byte[])_faces[source].Clone();
    }

    private void SetColor(Color color)
    {
        _color = color;
        _colorPreview.Background = new SolidColorBrush(color);
    }

    private void ColorWheel_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _colorWheel.CaptureMouse();
        PickWheelColor(e.GetPosition(_colorWheel));
        e.Handled = true;
    }

    private void ColorWheel_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) PickWheelColor(e.GetPosition(_colorWheel));
    }

    private void PickWheelColor(Point point)
    {
        double dx = point.X - _colorWheel.ActualWidth / 2;
        double dy = point.Y - _colorWheel.ActualHeight / 2;
        double radius = Math.Min(_colorWheel.ActualWidth, _colorWheel.ActualHeight) / 2;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance > radius) return;
        double hue = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360;
        SetColor(ColorFromHsv(hue, Math.Min(1, distance / radius), 1));
    }

    private static BitmapSource CreateColorWheel(int size)
    {
        byte[] pixels = new byte[size * size * 4];
        double center = (size - 1) / 2.0, radius = center;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - center, dy = y - center;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            int i = (y * size + x) * 4;
            if (distance > radius) continue;
            double hue = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360;
            Color c = ColorFromHsv(hue, distance / radius, 1);
            pixels[i] = c.B; pixels[i + 1] = c.G; pixels[i + 2] = c.R; pixels[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Color ColorFromHsv(double hue, double saturation, double value)
    {
        double chroma = value * saturation;
        double x = chroma * (1 - Math.Abs((hue / 60) % 2 - 1));
        double m = value - chroma;
        (double r, double g, double b) = hue switch
        {
            < 60 => (chroma, x, 0d), < 120 => (x, chroma, 0d), < 180 => (0d, chroma, x),
            < 240 => (0d, x, chroma), < 300 => (x, 0d, chroma), _ => (chroma, 0d, x)
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

    private void PushUndo()
    {
        _undo.Push(_faces.Select(face => (byte[])face.Clone()).ToArray());
        if (_undo.Count > 40)
        {
            var keep = _undo.Reverse().Take(40).Reverse().ToArray();
            _undo.Clear();
            foreach (var item in keep) _undo.Push(item);
        }
        _redo.Clear();
    }

    private void RunAction(string action)
    {
        switch (action)
        {
            case "Undo":
                if (_undo.Count == 0) return;
                _redo.Push(_faces.Select(face => (byte[])face.Clone()).ToArray());
                RestoreFaces(_undo.Pop());
                break;
            case "Redo":
                if (_redo.Count == 0) return;
                _undo.Push(_faces.Select(face => (byte[])face.Clone()).ToArray());
                RestoreFaces(_redo.Pop());
                break;
            case "Clear":
                PushUndo();
                _faces[_faceIndex] = CreateBlank();
                SynchronizeSharedTextures();
                RefreshCanvas();
                break;
        }
    }

    private void RestoreFaces(byte[][] snapshot)
    {
        for (int i = 0; i < 3; i++) _faces[i] = (byte[])snapshot[i].Clone();
        RefreshCanvas();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!control && (Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is ComboBox)) return;
        if (control && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && e.Key == Key.Z) RunAction("Redo");
        else if (control && e.Key == Key.Z) RunAction("Undo");
        else if (control && e.Key == Key.Y) RunAction("Redo");
        else if (e.Key == Key.Delete) RunAction("Clear");
        else if (e.Key == Key.P) _tool = "Pencil";
        else if (e.Key == Key.E) _tool = "Eraser";
        else if (e.Key == Key.G) _tool = "Fill";
        else if (e.Key == Key.I) _tool = "Picker";
        else if (e.Key is Key.D1 or Key.NumPad1) _brushSize = 1;
        else if (e.Key is Key.D2 or Key.NumPad2) _brushSize = 2;
        else if (e.Key is Key.D3 or Key.NumPad3) _brushSize = 3;
        else if (e.Key is Key.D4 or Key.NumPad4) _brushSize = 4;
        else if (e.Key is Key.D5 or Key.NumPad5) _brushSize = 6;
        else if (e.Key is Key.D6 or Key.NumPad6) _brushSize = 8;
        else return;
        e.Handled = true;
        var toolPanel = FindVisualChildren<Panel>(this).FirstOrDefault(p => p.Children.OfType<Button>().Any(b => b.Tag?.ToString() == "Pencil"));
        var sizePanel = FindVisualChildren<Panel>(this).FirstOrDefault(p => p.Children.OfType<Button>().Any(b => b.Tag is int));
        if (toolPanel != null) UpdateToolButtons(toolPanel);
        if (sizePanel != null) UpdateBrushButtons(sizePanel);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (T descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }
    private void RefreshCanvas()
    {
        _canvas.Source = BitmapSource.Create(CanvasSize, CanvasSize, 96, 96, PixelFormats.Bgra32, null, _faces[_faceIndex], CanvasSize * 4);
    }

    private static byte[] ExpandTextureTo32(BitmapSource source)
    {
        BitmapSource converted = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        if (converted.PixelWidth != 16 || converted.PixelHeight != 16)
            throw new ArgumentException("Texture editor input must be 16×16 pixels.", nameof(source));
        byte[] input = new byte[16 * 16 * 4];
        converted.CopyPixels(input, 16 * 4, 0);
        byte[] output = new byte[CanvasSize * CanvasSize * 4];
        for (int y = 0; y < CanvasSize; y++)
        for (int x = 0; x < CanvasSize; x++)
            Buffer.BlockCopy(input, ((y / 2) * 16 + x / 2) * 4, output, (y * CanvasSize + x) * 4, 4);
        return output;
    }

    private static BitmapSource Downsample(byte[] source)
    {
        byte[] pixels = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
        {
            int from = ((y * 2) * CanvasSize + x * 2) * 4;
            int to = (y * 16 + x) * 4;
            Buffer.BlockCopy(source, from, pixels, to, 4);
        }
        var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private void SaveResult()
    {
        string name = string.IsNullOrWhiteSpace(_nameBox.Text) ? "Custom Block" : _nameBox.Text.Trim();
        SynchronizeSharedTextures();
        Result = new TextureMakerResult(name, Downsample(_faces[0]), Downsample(_faces[1]), Downsample(_faces[2]));
        DialogResult = true;
    }
}
