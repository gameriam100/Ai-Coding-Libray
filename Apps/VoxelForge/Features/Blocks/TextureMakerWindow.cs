using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VoxelForge.Native;

internal sealed record TextureMakerResult(string Name, BitmapSource Top, BitmapSource Middle, BitmapSource Bottom);

internal sealed class TextureMakerWindow : Window
{
    private const int CanvasSize = 32;
    private readonly byte[][] _faces = [CreateBlank(), CreateBlank(), CreateBlank()];
    private readonly string[] _faceNames = ["Top", "Middle / sides", "Bottom"];
    private readonly Button[] _faceButtons = new Button[3];
    private readonly Image _canvas = new();
    private readonly TextBox _nameBox = new() { Text = "New Block", MinWidth = 180 };
    private readonly TextBox _hexBox = new() { Text = "#202020", Width = 88 };
    private readonly ComboBox _modeBox = new() { MinWidth = 190 };
    private int _faceIndex;
    private string _tool = "Pencil";
    private Color _color = Color.FromRgb(32, 32, 32);
    private bool _drawing;
    private (int X, int Y)? _lastPoint;

    public TextureMakerResult? Result { get; private set; }

    public TextureMakerWindow()
    {
        Title = "VoxelForge · Texture Maker";
        Width = 760;
        Height = 790;
        MinWidth = 620;
        MinHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
        ResizeMode = ResizeMode.CanResize;

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;

        var heading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        heading.Children.Add(new TextBlock { Text = "TEXTURE MAKER", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Brush("#172033"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) });
        heading.Children.Add(new TextBlock { Text = "Block name", VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#475569"), Margin = new Thickness(0, 0, 6, 0) });
        heading.Children.Add(_nameBox);
        heading.Children.Add(new TextBlock { Text = "Texture mode", VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#475569"), Margin = new Thickness(16, 0, 6, 0) });
        _modeBox.Items.Add("Shared texture");
        _modeBox.Items.Add("Separate sides");
        _modeBox.Items.Add("Share sides");
        _modeBox.SelectedIndex = 0;
        _modeBox.SelectionChanged += (_, _) =>
        {
            if (_modeBox.SelectedIndex == 0)
                CopyFaceToAll(_faceIndex);
        };
        heading.Children.Add(_modeBox);
        root.Children.Add(heading);

        var editor = new Grid { Margin = new Thickness(0, 14, 0, 14) };
        editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        editor.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(editor, 1);
        root.Children.Add(editor);

        var faces = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < 3; i++)
        {
            int index = i;
            var button = new Button { Content = _faceNames[i], Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 6, 8), MinWidth = 112 };
            button.Click += (_, _) => SelectFace(index);
            _faceButtons[i] = button;
            faces.Children.Add(button);
        }
        editor.Children.Add(faces);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        Grid.SetRow(tools, 1);
        editor.Children.Add(tools);
        foreach (string tool in new[] { "Pencil", "Eraser", "Fill", "Picker" })
        {
            var button = new Button { Content = tool, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Tag = tool };
            button.Click += (_, _) => { _tool = tool; UpdateToolButtons(tools); };
            tools.Children.Add(button);
        }
        tools.Children.Add(new TextBlock { Text = "Color", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) });
        tools.Children.Add(_hexBox);
        var applyColor = new Button { Content = "Apply", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(5, 0, 0, 0) };
        applyColor.Click += (_, _) => ApplyHexColor();
        tools.Children.Add(applyColor);
        foreach (string hex in new[] { "#202020", "#FFFFFF", "#A3A3A3", "#9B7653", "#3F7D3A", "#4B78B8", "#B74D42", "#D7B84C" })
        {
            var swatch = new Button { Width = 22, Height = 22, MinWidth = 22, Padding = new Thickness(0), Margin = new Thickness(3, 0, 0, 0), Background = Brush(hex), Tag = hex, ToolTip = hex };
            swatch.Click += (_, _) => { _hexBox.Text = hex; ApplyHexColor(); };
            tools.Children.Add(swatch);
        }

        var canvasHost = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(225, 231, 238)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(canvasHost, 2);
        editor.Children.Add(canvasHost);
        _canvas.Width = 512;
        _canvas.Height = 512;
        _canvas.Stretch = Stretch.Fill;
        RenderOptions.SetBitmapScalingMode(_canvas, BitmapScalingMode.NearestNeighbor);
        _canvas.MouseLeftButtonDown += Canvas_MouseDown;
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseLeftButtonUp += Canvas_MouseUp;
        canvasHost.Child = _canvas;

        var footer = new DockPanel { LastChildFill = false };
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        var note = new TextBlock
        {
            Text = "32×32 pixel editor · Middle is used on all four vertical block faces.",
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

        RefreshCanvas();
        UpdateFaceButtons();
        UpdateToolButtons(tools);
    }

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
        _faceIndex = index;
        UpdateFaceButtons();
        RefreshCanvas();
    }

    private void UpdateFaceButtons()
    {
        for (int i = 0; i < _faceButtons.Length; i++)
        {
            bool active = i == _faceIndex;
            _faceButtons[i].Background = active ? Brush("#DBEAFE") : Brushes.White;
            _faceButtons[i].BorderBrush = active ? Brush("#2563EB") : Brush("#CBD5E1");
        }
    }

    private void UpdateToolButtons(Panel panel)
    {
        foreach (Button button in panel.Children.OfType<Button>().Where(button => button.Tag is string))
        {
            bool active = string.Equals(button.Tag as string, _tool, StringComparison.OrdinalIgnoreCase);
            button.Background = active ? Brush("#DBEAFE") : Brushes.White;
            button.BorderBrush = active ? Brush("#2563EB") : Brush("#CBD5E1");
        }
    }

    private void ApplyHexColor()
    {
        try
        {
            _color = (Color)ColorConverter.ConvertFromString(_hexBox.Text.Trim())!;
            _hexBox.Text = $"#{_color.R:X2}{_color.G:X2}{_color.B:X2}";
        }
        catch
        {
            MessageBox.Show(this, "Enter a valid color such as #4B78B8.", "Invalid color", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _canvas.CaptureMouse();
        (int X, int Y)? point = GetPixel(e.GetPosition(_canvas));
        if (point is null) return;
        if (_tool == "Fill") Fill(point.Value.X, point.Value.Y);
        else if (_tool == "Picker") Pick(point.Value.X, point.Value.Y);
        else
        {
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
        int offset = (y * CanvasSize + x) * 4;
        pixels[offset] = color?.B ?? 0;
        pixels[offset + 1] = color?.G ?? 0;
        pixels[offset + 2] = color?.R ?? 0;
        pixels[offset + 3] = color?.A ?? 0;
        if (_modeBox.SelectedIndex == 0)
            CopyFaceToAll(_faceIndex);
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
        if (_modeBox.SelectedIndex == 0) CopyFaceToAll(_faceIndex);
    }

    private void Pick(int x, int y)
    {
        byte[] pixels = _faces[_faceIndex];
        int offset = (y * CanvasSize + x) * 4;
        _color = Color.FromArgb(pixels[offset + 3], pixels[offset + 2], pixels[offset + 1], pixels[offset]);
        _hexBox.Text = $"#{_color.R:X2}{_color.G:X2}{_color.B:X2}";
    }

    private void CopyFaceToAll(int source)
    {
        for (int i = 0; i < _faces.Length; i++)
            if (i != source) _faces[i] = (byte[])_faces[source].Clone();
    }

    private void RefreshCanvas()
    {
        _canvas.Source = BitmapSource.Create(CanvasSize, CanvasSize, 96, 96, PixelFormats.Bgra32, null, _faces[_faceIndex], CanvasSize * 4);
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
        Result = new TextureMakerResult(name, Downsample(_faces[0]), Downsample(_faces[1]), Downsample(_faces[2]));
        DialogResult = true;
    }
}
