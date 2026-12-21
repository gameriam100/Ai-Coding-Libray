using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

public sealed record CustomBlockMakerResult(string Name, bool[] Voxels);

public sealed class CustomBlockMakerWindow : Window
{
    private const int Size = 16;
    private readonly bool[] _voxels = new bool[Size * Size * Size];
    private readonly bool[] _selected = new bool[Size * Size * Size];
    private readonly Button[,] _cells = new Button[Size, Size];
    private readonly Viewport3D _viewport = new();
    private readonly TextBox _nameBox = new();
    private readonly TextBlock _layerLabel = new();
    private readonly Slider _layerSlider = new();
    private readonly TextBlock _countLabel = new();
    private int _layer;
    private bool _erase;
    private bool _selectMode;
    private double _yaw = -0.7;
    private double _pitch = 0.55;
    private double _distance = 30;

    public CustomBlockMakerResult? Result { get; private set; }

    public CustomBlockMakerWindow(string name = "Custom Block", bool[]? voxels = null)
    {
        Title = "VoxelForge · 3D Block Maker";
        Width = 1120;
        Height = 860;
        MinWidth = 860;
        MinHeight = 680;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("#EEF2F7");
        Foreground = Brush("#172033");
        if (voxels is { Length: 4096 }) Array.Copy(voxels, _voxels, _voxels.Length);

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14), LastChildFill = true };
        var leave = MakeButton("‹  Return to world", 150, 42, false);
        leave.Click += (_, _) => { DialogResult = false; };
        DockPanel.SetDock(leave, Dock.Right);
        header.Children.Add(leave);
        var title = new TextBlock { Text = "3D BLOCK MAKER", FontSize = 19, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#172033") };
        header.Children.Add(title);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var previewPanel = Panel("3D PREVIEW");
        _viewport.ClipToBounds = true;
        _viewport.Camera = new PerspectiveCamera(new Point3D(24, 22, 26), new Vector3D(-24, -18, -26), new Vector3D(0, 1, 0), 48);
        var previewContent = new Grid { MinHeight = 280 };
        previewContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        previewContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        previewContent.Children.Add(_viewport);
        var previewHint = new TextBlock { Text = "DRAG TO ROTATE  ·  SCROLL TO ZOOM", FontSize = 10, Foreground = Brush("#64748B"), Margin = new Thickness(10, 8, 10, 0) };
        Grid.SetRow(previewHint, 1);
        previewContent.Children.Add(previewHint);
        ((StackPanel)previewPanel.Child).Children.Add(previewContent);
        previewPanel.MouseWheel += (_, e) => { _distance = Math.Clamp(_distance - e.Delta / 120.0 * 2, 14, 64); UpdateCamera(); };
        previewPanel.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Left) { _lastDrag = e.GetPosition(previewPanel); previewPanel.CaptureMouse(); } };
        previewPanel.MouseUp += (_, _) => previewPanel.ReleaseMouseCapture();
        previewPanel.MouseMove += (_, e) =>
        {
            if (!previewPanel.IsMouseCaptured) return;
            Point p = e.GetPosition(previewPanel);
            if (_lastDrag is Point previous)
            {
                _yaw += (p.X - previous.X) * 0.008;
                _pitch = Math.Clamp(_pitch - (p.Y - previous.Y) * 0.008, -1.35, 1.35);
                UpdateCamera();
            }
            _lastDrag = p;
        };
        previewPanel.LostMouseCapture += (_, _) => _lastDrag = null;
        Grid.SetColumn(previewPanel, 0);
        body.Children.Add(previewPanel);

        var editorPanel = Panel("16 × 16 × 16 VOXEL CHUNK");
        var editor = new StackPanel { Margin = new Thickness(12) };
        var toolRow = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
        var draw = MakeButton("✎  Draw", 0, 38, true);
        var erase = MakeButton("⌫  Erase", 0, 38, false);
        var select = MakeButton("⌗  Select", 0, 38, false);
        draw.Click += (_, _) => { _erase = false; _selectMode = false; SetToolState(draw, erase, select); };
        erase.Click += (_, _) => { _erase = true; _selectMode = false; SetToolState(erase, draw, select); };
        select.Click += (_, _) => { _erase = false; _selectMode = true; SetToolState(select, draw, erase); };
        toolRow.Children.Add(draw);
        toolRow.Children.Add(erase);
        toolRow.Children.Add(select);
        editor.Children.Add(toolRow);

        var layerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _layerLabel.Text = "LAYER 00 / 15";
        _layerLabel.FontWeight = FontWeights.SemiBold;
        _layerLabel.Foreground = Brush("#334155");
        DockPanel.SetDock(_layerLabel, Dock.Left);
        layerRow.Children.Add(_layerLabel);
        _layerSlider.Minimum = 0;
        _layerSlider.Maximum = 15;
        _layerSlider.Value = 0;
        _layerSlider.TickFrequency = 1;
        _layerSlider.IsSnapToTickEnabled = true;
        _layerSlider.ValueChanged += (_, _) => { _layer = (int)_layerSlider.Value; RefreshGrid(); };
        layerRow.Children.Add(_layerSlider);
        editor.Children.Add(layerRow);

        var gridBorder = new Border { Background = Brush("#FFFFFF"), BorderBrush = Brush("#DBE3EC"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Center };
        var grid = new UniformGrid { Rows = 16, Columns = 16 };
        for (int z = 15; z >= 0; z--)
        for (int x = 0; x < 16; x++)
        {
            int cx = x, cz = z;
            var cell = new Button { Margin = new Thickness(1), Padding = new Thickness(0), MinWidth = 22, MinHeight = 22, Background = Brush("#F7F9FC"), BorderBrush = Brush("#CBD5E1"), BorderThickness = new Thickness(1), ToolTip = $"X {x}, Z {z}" };
            cell.Click += (_, _) =>
            {
                if (_selectMode) SetSelected(cx, cz, !_selected[Index(cx, _layer, cz)]);
                else ToggleCell(cx, cz);
            };
            cell.MouseEnter += (_, _) =>
            {
                if (Mouse.LeftButton != MouseButtonState.Pressed) return;
                if (_selectMode) SetSelected(cx, cz, true);
                else SetCell(cx, cz, !_erase);
            };
            _cells[x, z] = cell;
            grid.Children.Add(cell);
        }
        gridBorder.Child = grid;
        editor.Children.Add(gridBorder);
        _countLabel.Text = "0 / 4096 voxels";
        _countLabel.Foreground = Brush("#64748B");
        _countLabel.Margin = new Thickness(0, 9, 0, 0);
        editor.Children.Add(_countLabel);
        ((StackPanel)editorPanel.Child).Children.Add(editor);
        Grid.SetColumn(editorPanel, 1);
        body.Children.Add(editorPanel);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = true };
        var create = MakeButton("CREATE BLOCK", 160, 46, true);
        create.Click += (_, _) =>
        {
            string blockName = string.IsNullOrWhiteSpace(_nameBox.Text) ? "Custom Block" : _nameBox.Text.Trim();
            Result = new CustomBlockMakerResult(blockName[..Math.Min(32, blockName.Length)], (bool[])_voxels.Clone());
            DialogResult = true;
        };
        DockPanel.SetDock(create, Dock.Right);
        footer.Children.Add(create);
        _nameBox.Text = name;
        _nameBox.MaxLength = 32;
        _nameBox.Width = 250;
        _nameBox.Height = 40;
        _nameBox.Padding = new Thickness(10, 7, 10, 7);
        _nameBox.VerticalContentAlignment = VerticalAlignment.Center;
        _nameBox.Background = Brush("#202A38");
        _nameBox.Foreground = Brushes.White;
        _nameBox.BorderBrush = Brush("#42516A");
        var nameStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameStack.Children.Add(new TextBlock { Text = "NAME", Foreground = Brush("#64748B"), FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        nameStack.Children.Add(_nameBox);
        footer.Children.Add(nameStack);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        SetToolState(draw, erase);
        RefreshGrid();
        RebuildPreview();
    }

    private Point? _lastDrag;

    private void ToggleCell(int x, int z) => SetCell(x, z, !_voxels[Index(x, _layer, z)]);

    private void SetSelected(int x, int z, bool selected)
    {
        _selected[Index(x, _layer, z)] = selected;
        RefreshGrid();
    }

    private void SetCell(int x, int z, bool filled)
    {
        int index = Index(x, _layer, z);
        if (_voxels[index] == filled) return;
        _voxels[index] = filled;
        RefreshGrid();
        RebuildPreview();
    }

    private void RefreshGrid()
    {
        int count = 0;
        for (int y = 0; y < 16; y++)
            for (int z = 0; z < 16; z++)
                for (int x = 0; x < 16; x++)
                    if (_voxels[Index(x, y, z)]) count++;
        _layerLabel.Text = $"LAYER {_layer:00} / 15";
        _countLabel.Text = $"{count:N0} / 4096 voxels";
        for (int z = 0; z < 16; z++)
        for (int x = 0; x < 16; x++)
        {
            bool filled = _voxels[Index(x, _layer, z)];
            bool selected = _selected[Index(x, _layer, z)];
            _cells[x, z].Background = selected ? Brush("#FEF3C7") : filled ? Brush("#DBEAFE") : Brush("#F7F9FC");
            _cells[x, z].BorderBrush = selected ? Brush("#D97706") : filled ? Brush("#2563EB") : Brush("#CBD5E1");
        }
    }

    private void RebuildPreview()
    {
        var mesh = new MeshGeometry3D();
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
        for (int x = 0; x < 16; x++)
        {
            if (!_voxels[Index(x, y, z)]) continue;
            AddCube(mesh, x, y, z);
        }
        mesh.Freeze();
        var material = new DiffuseMaterial(Brush("#6FA8E8"));
        var model = new GeometryModel3D(mesh, material) { BackMaterial = material };
        var group = new Model3DGroup();
        group.Children.Add(new AmbientLight(Color.FromRgb(120, 130, 150)));
        group.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-1, -2, -1)));
        group.Children.Add(model);
        var visual = new ModelVisual3D { Content = group };
        _viewport.Children.Clear();
        _viewport.Children.Add(visual);
    }

    private static void AddCube(MeshGeometry3D mesh, int x, int y, int z)
    {
        double a = x / 16.0 - 0.5, b = y / 16.0, c = z / 16.0 - 0.5;
        double d = 1.0 / 16.0;
        Point3D[] p =
        [
            new(a,b,c), new(a+d,b,c), new(a+d,b+d,c), new(a,b+d,c),
            new(a,b,c+d), new(a+d,b,c+d), new(a+d,b+d,c+d), new(a,b+d,c+d)
        ];
        int[] faces = [0,3,2,0,2,1,4,5,6,4,6,7,0,1,5,0,5,4,3,7,6,3,6,2,0,4,7,0,7,3,1,2,6,1,6,5];
        foreach (int index in faces)
        {
            mesh.Positions.Add(p[index]);
            mesh.TriangleIndices.Add(mesh.Positions.Count - 1);
        }
    }

    private void UpdateCamera()
    {
        double cp = Math.Cos(_pitch);
        var direction = new Vector3D(Math.Sin(_yaw) * cp, Math.Sin(_pitch), Math.Cos(_yaw) * cp);
        var position = new Point3D(direction.X * _distance, 0.5 + direction.Y * _distance, direction.Z * _distance);
        _viewport.Camera = new PerspectiveCamera(position, new Vector3D(-position.X, 0.5 - position.Y, -position.Z), new Vector3D(0, 1, 0), 48);
    }

    private static int Index(int x, int y, int z) => x + 16 * (z + 16 * y);
    private static Border Panel(string title)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brush("#9AA9BC"), Margin = new Thickness(12, 10, 12, 8) });
        var border = new Border { Background = Brush("#F7F9FC"), BorderBrush = Brush("#DBE3EC"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Child = stack };
        border.Tag = stack;
        return border;
    }

    private static Button MakeButton(string text, double width, double height, bool primary) => new()
    {
        Content = text,
        Width = width <= 0 ? double.NaN : width,
        Height = height,
        Padding = new Thickness(12, 6, 12, 6),
        Margin = new Thickness(3),
        FontWeight = FontWeights.SemiBold,
        Foreground = primary ? Brushes.White : Brush("#334155"),
        Background = primary ? Brush("#2563EB") : Brushes.White,
        BorderBrush = primary ? Brush("#2563EB") : Brush("#DBE3EC"),
        BorderThickness = new Thickness(1),
        HorizontalContentAlignment = HorizontalAlignment.Center
    };

    private static void SetToolState(Button active, params Button[] inactive)
    {
        active.Background = Brush("#EFF6FF");
        active.Foreground = Brush("#1D4ED8");
        active.BorderBrush = Brush("#93C5FD");
        active.BorderThickness = new Thickness(2);
        foreach (Button button in inactive)
        {
            button.Background = Brushes.White;
            button.Foreground = Brush("#334155");
            button.BorderBrush = Brush("#DBE3EC");
            button.BorderThickness = new Thickness(1);
        }
    }

    private static SolidColorBrush Brush(string hex) => new((Color)ColorConverter.ConvertFromString(hex)!);
}
