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

internal sealed partial class TextureMakerWindow
{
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

}
