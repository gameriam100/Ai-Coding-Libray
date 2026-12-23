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
    private void SetSelectionCorner(Cell cell)
    {
        if (_selectionPickMode != 1)
        {
            _selectionA = cell;
            _selectionB = cell;
            _selectionPickMode = 1;
            ShowStatus($"Pos 1 set: {cell.X}, {cell.Y}, {cell.Z}. Right-click Pos 2.");
        }
        else
        {
            _selectionB = cell;
            _selectionPickMode = 2;
            int sx = Math.Abs(_selectionA!.Value.X - cell.X) + 1;
            int sy = Math.Abs(_selectionA.Value.Y - cell.Y) + 1;
            int sz = Math.Abs(_selectionA.Value.Z - cell.Z) + 1;
            ShowStatus($"Selection created: {sx} × {sy} × {sz}.");
        }
        UpdateSelectionInfo();
        UpdateSelectionVisual();
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void PickCornerA_Click(object sender, RoutedEventArgs e)
    {
        _selectionPickMode = 1;
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        OpenGlViewport.Focus();
    }

    private void PickCornerB_Click(object sender, RoutedEventArgs e)
    {
        _selectionPickMode = 2;
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        OpenGlViewport.Focus();
    }

    private void CancelSelectionPick_Click(object sender, RoutedEventArgs e) => CancelSelectionPick();

    private void CancelSelectionPick()
    {
        _selectionPickMode = 0;
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        ShowStatus("Selection corner picking cancelled.");
    }

    private void UpdateSelectionPickBanner()
    {
        if (SelectionPickBanner is not null) SelectionPickBanner.Visibility = Visibility.Collapsed;
    }

    private void SelectionActionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !_editorStateInitialized) return;
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void UpdateSelectionActionDescription() { }

    private const int MaximumSelectionPreviewCells = 8192;

    private void UpdateSelectionOperationPreview(Cell? hoveredCell)
    {
        Cell? start = _selectionA;
        Cell? end = _selectionB;
        if (_selectionPickMode == 1 && start is Cell first)
            end = hoveredCell ?? first;
        else if (start is null && hoveredCell is Cell hovered)
            start = end = hovered;

        if (!start.HasValue || !end.HasValue)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            CoordinatesLabel.Text = hoveredCell is Cell coordinate
                ? $"X {coordinate.X}  Y {coordinate.Y}  Z {coordinate.Z}"
                : "—";
            return;
        }

        Cell a = start.Value;
        Cell b = end.Value;
        int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        int minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        string action = (SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill";
        string signature = $"selection-preview:{minX},{minY},{minZ}:{maxX},{maxY},{maxZ}|{action}|{SelectedBlock.Id}|{_voxelRevision}|{_selectionPickMode}";
        if (signature == _lastPreviewSignature) return;
        _lastPreviewSignature = signature;

        var validCells = new HashSet<Cell>();
        var breakTargets = new HashSet<Cell>();
        int examined = 0;
        bool truncated = false;
        for (int x = minX; x <= maxX && !truncated; x++)
        for (int y = minY; y <= maxY && !truncated; y++)
        for (int z = minZ; z <= maxZ; z++)
        {
            if (examined >= MaximumSelectionPreviewCells)
            {
                truncated = true;
                break;
            }
            examined++;
            var cell = new Cell(x, y, z);
            if (!InBounds(cell)) continue;

            bool occupied = _voxels.TryGetValue(cell, out BlockDefinition? existing);
            if (action == "Clear")
            {
                if (occupied) breakTargets.Add(cell);
                continue;
            }

            bool ex = x == minX || x == maxX;
            bool ey = y == minY || y == maxY;
            bool ez = z == minZ || z == maxZ;
            bool shell = ex || ey || ez;
            bool edge = (ex && ey) || (ex && ez) || (ey && ez);
            bool checker = ((x - minX) + (y - minY) + (z - minZ)) % 2 == 0;
            bool write = action switch
            {
                "Fill" => true,
                "Replace" => occupied,
                "Hollow" => shell,
                "Walls" => ex || ez,
                "Ceiling" => y == maxY,
                "Frame" => edge,
                "Pillars" => ex && ez,
                "Checkerboard" => checker,
                _ => false
            };
            if (!write || (occupied && existing!.Id == SelectedBlock.Id)) continue;
            validCells.Add(cell);
        }

        SetPreviewGeometry(BuildPreviewSurfaceVertices(
            validCells, PreviewValidColor,
            new HashSet<Cell>(), PreviewInvalidColor,
            null, PreviewWarningColor,
            breakTargets, PreviewBreakTargetColor,
            includeInternalCellEdges: true));
        long sizeX = (long)maxX - minX + 1;
        long sizeY = (long)maxY - minY + 1;
        long sizeZ = (long)maxZ - minZ + 1;
        int previewCount = validCells.Count + breakTargets.Count;
        CoordinatesLabel.Text = $"{action.ToUpperInvariant()} · {sizeX}×{sizeY}×{sizeZ} · {previewCount}{(truncated ? "+" : "")} BLOCKS";
        ModeLabelText(previewCount > 0);
    }

    private void SelectionView_Click(object sender, RoutedEventArgs e)
    {
        if (!_editorStateInitialized) return;
        if (_isInteractive && _interactiveMenuOpen) CloseInteractiveMenu();
        else if (!_isInteractive) EnterInteractiveMode();
    }

    private void SelectionVisible_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _selectionVisible = SelectionVisibleBox.IsChecked == true;
        UpdateSelectionVisual();
    }

    private void ResetSelection_Click(object sender, RoutedEventArgs e)
    {
        _selectionA = null; _selectionB = null; _selectionPickMode = 0;
        UpdateSelectionInfo(); UpdateSelectionVisual(); UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void UpdateSelectionInfo()
    {
        if (SelectionInfoLabel is null) return;
        if (_selectionPickMode != 2 || _selectionA is null || _selectionB is null)
        {
            SelectionInfoLabel.Text = _selectionPickMode == 1
                ? "Pos 2 · Right-click a block to finish"
                : "Pos 1 · Right-click a block to start";
            return;
        }
        var a = _selectionA.Value; var b = _selectionB.Value;
        int sx = Math.Abs(a.X - b.X) + 1, sy = Math.Abs(a.Y - b.Y) + 1, sz = Math.Abs(a.Z - b.Z) + 1;
        SelectionInfoLabel.Text = $"Pos 2 · {sx} × {sy} × {sz}";
    }

    private void UpdateSelectionVisual()
    {
        var vertices = new List<float>(512);
        static void AddVertex(List<float> output, Point3D p, Color color)
        {
            output.Add((float)p.X); output.Add((float)p.Y); output.Add((float)p.Z);
            output.Add(color.R / 255f); output.Add(color.G / 255f); output.Add(color.B / 255f); output.Add(color.A / 255f);
        }
        static void AddLine(List<float> output, Point3D a, Point3D b, Color color)
        {
            AddVertex(output, a, color); AddVertex(output, b, color);
        }
        static void AddWireCube(List<float> output, Point3D center, double size, Color color)
        {
            double h = size * 0.5;
            Point3D[] p =
            [
                new(center.X-h,center.Y-h,center.Z-h), new(center.X+h,center.Y-h,center.Z-h),
                new(center.X+h,center.Y+h,center.Z-h), new(center.X-h,center.Y+h,center.Z-h),
                new(center.X-h,center.Y-h,center.Z+h), new(center.X+h,center.Y-h,center.Z+h),
                new(center.X+h,center.Y+h,center.Z+h), new(center.X-h,center.Y+h,center.Z+h)
            ];
            int[] edges = [0,1,1,2,2,3,3,0,4,5,5,6,6,7,7,4,0,4,1,5,2,6,3,7];
            for (int i = 0; i < edges.Length; i += 2) AddLine(output, p[edges[i]], p[edges[i+1]], color);
        }

        if (_selectionVisible && _selectionA is not null && _selectionB is not null && IsSelectionToolActive())
        {
            var a = _selectionA.Value; var b = _selectionB.Value;
            double x0 = Math.Min(a.X, b.X) - 0.015, x1 = Math.Max(a.X, b.X) + 1.015;
            double y0 = Math.Min(a.Y, b.Y) - 0.015, y1 = Math.Max(a.Y, b.Y) + 1.015;
            double z0 = Math.Min(a.Z, b.Z) - 0.015, z1 = Math.Max(a.Z, b.Z) + 1.015;
            Point3D[] p =
            [
                new(x0,y0,z0), new(x1,y0,z0), new(x1,y1,z0), new(x0,y1,z0),
                new(x0,y0,z1), new(x1,y0,z1), new(x1,y1,z1), new(x0,y1,z1)
            ];
            Color boxColor = Color.FromArgb(245, 245, 158, 11);
            int[] edges = [0,1,1,2,2,3,3,0,4,5,5,6,6,7,7,4,0,4,1,5,2,6,3,7];
            for (int i = 0; i < edges.Length; i += 2) AddLine(vertices, p[edges[i]], p[edges[i+1]], boxColor);

            foreach (var descriptor in GetSelectionHandleDescriptors())
            {
                double scale = descriptor.Scale;
                if (descriptor.Kind == "resize")
                {
                    Color color = descriptor.Axis switch
                    {
                        "x" => Color.FromRgb(239, 68, 68),
                        "y" => Color.FromRgb(22, 163, 74),
                        _ => Color.FromRgb(37, 99, 235)
                    };
                    AddLine(vertices, descriptor.Start, descriptor.End, color);
                    Vector3D direction = AxisVector(descriptor.Axis);
                    AddWireCube(vertices, descriptor.Origin + direction * (0.98 * scale), 0.27 * scale, color);
                    AddWireCube(vertices, descriptor.Origin - direction * (0.98 * scale), 0.27 * scale, color);
                }
                else if (descriptor.Kind == "move-axis")
                {
                    Color color = descriptor.Axis switch
                    {
                        "x" => Color.FromRgb(249, 115, 22),
                        "y" => Color.FromRgb(13, 148, 136),
                        _ => Color.FromRgb(124, 58, 237)
                    };
                    Vector3D direction = AxisVector(descriptor.Axis);
                    AddLine(vertices, descriptor.Origin + direction * (0.18 * scale), descriptor.End, color);
                    AddWireCube(vertices, descriptor.Origin + direction * (1.22 * scale), 0.24 * scale, color);
                }
                else AddWireCube(vertices, descriptor.Origin, 0.44 * scale, Color.FromRgb(248, 250, 252));
            }
        }
        if (_activeTab == "attributes")
        {
            foreach (Cell cell in _attributeSelectedBlocks.Take(512))
                AddWireCube(vertices, new Point3D(cell.X + 0.5, cell.Y + 0.5, cell.Z + 0.5),
                    1.04, Color.FromArgb(240, 250, 204, 21));
        }
        float[] lineVertices = vertices.ToArray();
        _renderBackend.SetOverlayLines(lineVertices);
        _renderBackend.SetSelectionFill(BuildSelectionFillVertices());
        RequestViewportRender();
    }

    private float[] BuildSelectionFillVertices()
    {
        if (!_selectionVisible || _selectionA is null || _selectionB is null || !IsSelectionToolActive()) return Array.Empty<float>();
        Cell a = _selectionA.Value, b = _selectionB.Value;
        float x0 = Math.Min(a.X, b.X) - 0.012f, x1 = Math.Max(a.X, b.X) + 1.012f;
        float y0 = Math.Min(a.Y, b.Y) - 0.012f, y1 = Math.Max(a.Y, b.Y) + 1.012f;
        float z0 = Math.Min(a.Z, b.Z) - 0.012f, z1 = Math.Max(a.Z, b.Z) + 1.012f;
        Point3D[] p =
        [
            new(x0,y0,z0), new(x1,y0,z0), new(x1,y1,z0), new(x0,y1,z0),
            new(x0,y0,z1), new(x1,y0,z1), new(x1,y1,z1), new(x0,y1,z1)
        ];
        int[][] faces = [[0,1,2,3],[4,7,6,5],[0,4,5,1],[3,2,6,7],[0,3,7,4],[1,5,6,2]];
        var output = new List<float>(6 * 6 * 7);
        Color fill = Color.FromArgb(66, 56, 189, 248);
        float r = fill.R / 255f, g = fill.G / 255f, bl = fill.B / 255f, alpha = fill.A / 255f;
        foreach (var face in faces)
        {
            Add(p[face[0]]); Add(p[face[1]]); Add(p[face[2]]);
            Add(p[face[0]]); Add(p[face[2]]); Add(p[face[3]]);
        }
        return output.ToArray();

        void Add(Point3D point)
        {
            output.Add((float)point.X); output.Add((float)point.Y); output.Add((float)point.Z);
            output.Add(r); output.Add(g); output.Add(bl); output.Add(alpha);
        }
    }

    private List<SelectionHandleDescriptor> GetSelectionHandleDescriptors()
    {
        var result = new List<SelectionHandleDescriptor>();
        if (!_selectionVisible || _selectionA is null || _selectionB is null || !IsSelectionToolActive()) return result;
        var a = _selectionA.Value;
        var b = _selectionB.Value;
        double minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        double minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        double minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        double midX = (minX + maxX + 1) / 2.0;
        double midY = (minY + maxY + 1) / 2.0;
        double midZ = (minZ + maxZ + 1) / 2.0;
        double scale = GetSelectionHandleScale(new Point3D(midX, midY, midZ));
        var center = new Point3D(midX, midY, midZ);

        foreach (string axis in new[] { "x", "y", "z" })
        {
            Vector3D direction = AxisVector(axis);
            Point3D resizeOrigin = axis switch
            {
                "x" => new Point3D(midX, minY - 0.32 * scale, minZ - 0.32 * scale),
                "y" => new Point3D(minX - 0.32 * scale, midY, minZ - 0.32 * scale),
                _ => new Point3D(minX - 0.32 * scale, minY - 0.32 * scale, midZ)
            };
            result.Add(new SelectionHandleDescriptor("resize", axis, resizeOrigin,
                resizeOrigin - direction * (1.30 * scale), resizeOrigin + direction * (1.30 * scale), scale));
            result.Add(new SelectionHandleDescriptor("move-axis", axis, center,
                center, center + direction * (1.55 * scale), scale));
        }
        result.Add(new SelectionHandleDescriptor("move", "", center, center, center, scale));
        return result;
    }

    private double GetSelectionHandleScale(Point3D center)
    {
        if (CurrentCamera is OrthographicCamera ortho) return Math.Clamp(ortho.Width / 24.0, 1.0, 5.0);
        if (CurrentCamera is PerspectiveCamera perspective)
            return Math.Clamp(1.0 + Math.Max(0, (perspective.Position - center).Length - 18.0) / 28.0, 1.0, 5.0);
        return 1.0;
    }

    private static Vector3D AxisVector(string axis) => axis switch
    {
        "x" => new Vector3D(1, 0, 0),
        "y" => new Vector3D(0, 1, 0),
        _ => new Vector3D(0, 0, 1)
    };

    private Point? ProjectWorldPoint(Point3D world)
    {
        double viewportWidth = RendererViewportWidthDip;
        double viewportHeight = RendererViewportHeightDip;
        if (CurrentCamera is not Camera camera || viewportWidth <= 0 || viewportHeight <= 0) return null;
        Point3D cameraPosition;
        Vector3D forward;
        Vector3D up;
        if (camera is PerspectiveCamera perspective)
        {
            cameraPosition = perspective.Position;
            forward = perspective.LookDirection;
            up = perspective.UpDirection;
        }
        else if (camera is OrthographicCamera orthographic)
        {
            cameraPosition = orthographic.Position;
            forward = orthographic.LookDirection;
            up = orthographic.UpDirection;
        }
        else return null;
        if (forward.LengthSquared < 1e-10 || up.LengthSquared < 1e-10) return null;
        forward.Normalize(); up.Normalize();
        Vector3D right = Vector3D.CrossProduct(forward, up);
        if (right.LengthSquared < 1e-10) return null;
        right.Normalize();
        Vector3D trueUp = Vector3D.CrossProduct(right, forward);
        trueUp.Normalize();
        Vector3D relative = world - cameraPosition;
        double depth = Vector3D.DotProduct(relative, forward);
        if (camera is PerspectiveCamera p)
        {
            if (depth <= 0.001) return null;
            double aspect = viewportWidth / viewportHeight;
            double scale = Math.Tan(p.FieldOfView * Math.PI / 360.0);
            // Match the horizontal-FOV projection used by the OpenGL renderer.
            double nx = Vector3D.DotProduct(relative, right) / (depth * scale);
            double ny = Vector3D.DotProduct(relative, trueUp) * aspect / (depth * scale);
            return new Point((nx + 1) * 0.5 * viewportWidth, (1 - ny) * 0.5 * viewportHeight);
        }
        if (camera is OrthographicCamera o)
        {
            double aspect = viewportWidth / viewportHeight;
            double nx = Vector3D.DotProduct(relative, right) / (o.Width / 2.0);
            double ny = Vector3D.DotProduct(relative, trueUp) / (o.Width / (2.0 * aspect));
            return new Point((nx + 1) * 0.5 * viewportWidth, (1 - ny) * 0.5 * viewportHeight);
        }
        return null;
    }

    private static double Dot2D(Vector left, Vector right) => left.X * right.X + left.Y * right.Y;

    private static double DistanceToScreenSegment(Point point, Point a, Point b)
    {
        Vector segment = b - a;
        double lengthSquared = segment.LengthSquared;
        double t = lengthSquared > 1e-8 ? Math.Clamp(Dot2D(point - a, segment) / lengthSquared, 0, 1) : 0;
        return (point - (a + segment * t)).Length;
    }

    private SelectionHandleHit? HitSelectionHandle(Point point)
    {
        SelectionHandleHit? nearest = null;
        double nearestDistance = 28;
        foreach (var descriptor in GetSelectionHandleDescriptors())
        {
            var originScreen = ProjectWorldPoint(descriptor.Origin);
            if (originScreen is null) continue;
            if (descriptor.Kind == "move")
            {
                double distance = (point - originScreen.Value).Length;
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = new SelectionHandleHit("move", "", 0, new Vector(), 1);
                }
                continue;
            }
            var startScreen = ProjectWorldPoint(descriptor.Start);
            var endScreen = ProjectWorldPoint(descriptor.End);
            if (startScreen is null || endScreen is null) continue;
            double distanceToLine = DistanceToScreenSegment(point, startScreen.Value, endScreen.Value);
            if (distanceToLine >= nearestDistance) continue;
            var positiveWorld = descriptor.Origin + AxisVector(descriptor.Axis) * descriptor.Scale;
            var negativeWorld = descriptor.Origin - AxisVector(descriptor.Axis) * descriptor.Scale;
            var positiveScreen = ProjectWorldPoint(positiveWorld);
            var negativeScreen = ProjectWorldPoint(negativeWorld);
            int side = 1;
            if (descriptor.Kind == "resize" && positiveScreen is not null && negativeScreen is not null)
                side = (point - positiveScreen.Value).Length <= (point - negativeScreen.Value).Length ? 1 : -1;
            Point? unitAxisScreen = ProjectWorldPoint(descriptor.Origin + AxisVector(descriptor.Axis));
            Vector screenAxis = unitAxisScreen is not null
                ? unitAxisScreen.Value - originScreen.Value
                : endScreen.Value - originScreen.Value;
            nearestDistance = distanceToLine;
            nearest = new SelectionHandleHit(descriptor.Kind, descriptor.Axis, side, screenAxis, Math.Max(screenAxis.LengthSquared, 1));
        }
        return nearest;
    }

    private void BeginSelectionHandleDrag(SelectionHandleHit hit, Point point)
    {
        if (_selectionA is null || _selectionB is null) return;
        var a = _selectionA.Value;
        var b = _selectionB.Value;
        Point3D center = new((Math.Min(a.X, b.X) + Math.Max(a.X, b.X) + 1) / 2.0,
            (Math.Min(a.Y, b.Y) + Math.Max(a.Y, b.Y) + 1) / 2.0,
            (Math.Min(a.Z, b.Z) + Math.Max(a.Z, b.Z) + 1) / 2.0);
        Point? centerScreen = ProjectWorldPoint(center);
        Point? xScreen = ProjectWorldPoint(center + new Vector3D(1, 0, 0));
        Point? zScreen = ProjectWorldPoint(center + new Vector3D(0, 0, 1));
        Vector sx = centerScreen is not null && xScreen is not null ? xScreen.Value - centerScreen.Value : new Vector(48, 0);
        Vector sz = centerScreen is not null && zScreen is not null ? zScreen.Value - centerScreen.Value : new Vector(0, 48);
        double determinant = sx.X * sz.Y - sz.X * sx.Y;
        _selectionDrag = new SelectionDragState
        {
            Kind = hit.Kind,
            Axis = hit.Axis,
            Side = hit.Side,
            StartA = a,
            StartB = b,
            StartPoint = point,
            ScreenAxis = hit.ScreenAxis,
            AxisLengthSquared = hit.AxisLengthSquared,
            ScreenXAxis = sx,
            ScreenZAxis = sz,
            ScreenBasisDeterminant = Math.Abs(determinant) < 0.001 ? 0 : determinant
        };
        _selectionDragTotal = new Vector();
        OpenGlViewport.Focus();
    }

    private void UpdateSelectionHandleDrag(Vector mouseDelta)
    {
        if (_selectionDrag is not { } drag) return;
        Cell a = drag.StartA;
        Cell b = drag.StartB;
        if (drag.Kind == "resize")
        {
            int av = GetCellAxis(a, drag.Axis), bv = GetCellAxis(b, drag.Axis);
            bool editA = drag.Side > 0 ? av >= bv : av <= bv;
            int startCoord = editA ? av : bv;
            int otherCoord = editA ? bv : av;
            int steps = (int)Math.Round(Dot2D(mouseDelta, drag.ScreenAxis) / drag.AxisLengthSquared) * drag.Side;
            int next = drag.Axis == "y"
                ? Math.Clamp(startCoord + steps, 0, WorldHeight - 1)
                : (int)Math.Clamp((long)startCoord + steps, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);
            next = drag.Side > 0 ? Math.Max(otherCoord, next) : Math.Min(otherCoord, next);
            if (editA) a = WithCellAxis(a, drag.Axis, next); else b = WithCellAxis(b, drag.Axis, next);
        }
        else if (drag.Kind == "move-axis")
        {
            int av = GetCellAxis(a, drag.Axis), bv = GetCellAxis(b, drag.Axis);
            int min = Math.Min(av, bv), max = Math.Max(av, bv);
            int steps = (int)Math.Round(Dot2D(mouseDelta, drag.ScreenAxis) / drag.AxisLengthSquared);
            steps = drag.Axis == "y"
                ? Math.Clamp(steps, -min, WorldHeight - 1 - max)
                : (int)Math.Clamp((long)steps, -MaxHorizontalBlockCoordinate - (long)min, MaxHorizontalBlockCoordinate - (long)max);
            a = WithCellAxis(a, drag.Axis, av + steps);
            b = WithCellAxis(b, drag.Axis, bv + steps);
        }
        else if (drag.Kind == "move" && drag.ScreenBasisDeterminant != 0)
        {
            int moveX = (int)Math.Round((mouseDelta.X * drag.ScreenZAxis.Y - mouseDelta.Y * drag.ScreenZAxis.X) / drag.ScreenBasisDeterminant);
            int moveZ = (int)Math.Round((drag.ScreenXAxis.X * mouseDelta.Y - drag.ScreenXAxis.Y * mouseDelta.X) / drag.ScreenBasisDeterminant);
            int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
            int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
            moveX = (int)Math.Clamp((long)moveX, -MaxHorizontalBlockCoordinate - (long)minX, MaxHorizontalBlockCoordinate - (long)maxX);
            moveZ = (int)Math.Clamp((long)moveZ, -MaxHorizontalBlockCoordinate - (long)minZ, MaxHorizontalBlockCoordinate - (long)maxZ);
            a = a with { X = a.X + moveX, Z = a.Z + moveZ };
            b = b with { X = b.X + moveX, Z = b.Z + moveZ };
        }
        _selectionA = a;
        _selectionB = b;
        UpdateSelectionInfo();
        UpdateSelectionVisual();
    }

    private static int GetCellAxis(Cell cell, string axis) => axis switch { "x" => cell.X, "y" => cell.Y, _ => cell.Z };

    private static Cell WithCellAxis(Cell cell, string axis, int value) => axis switch
    {
        "x" => cell with { X = value },
        "y" => cell with { Y = value },
        _ => cell with { Z = value }
    };

    private void ApplySelection_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionA is null || _selectionB is null) { ShowStatus("Pick both selection corners first."); return; }
        var a = _selectionA.Value; var b = _selectionB.Value;
        int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        int minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        string action = (SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill";
        PushUndo();
        var changedCells = new List<Cell>();
        if (action is "Fill" or "Clear")
        {
            for (int x = minX; x <= maxX; x++)
            for (int z = minZ; z <= maxZ; z++)
            {
                var columnChanges = action == "Fill"
                    ? SetVerticalVoxelSpan(x, z, minY, maxY - minY + 1, SelectedBlock)
                    : RemoveVerticalVoxelSpan(x, z, minY, maxY - minY + 1);
                changedCells.AddRange(columnChanges);
            }
        }
        else
        {
            for (int x = minX; x <= maxX; x++)
            for (int y = minY; y <= maxY; y++)
            for (int z = minZ; z <= maxZ; z++)
            {
                bool ex = x == minX || x == maxX;
                bool ey = y == minY || y == maxY;
                bool ez = z == minZ || z == maxZ;
                bool shell = ex || ey || ez;
                bool edge = (ex && ey) || (ex && ez) || (ey && ez);
                bool checker = ((x - minX) + (y - minY) + (z - minZ)) % 2 == 0;
                var cell = new Cell(x, y, z);
                bool occupied = _voxels.ContainsKey(cell);
                bool write = action switch
                {
                    "Replace" => occupied,
                    "Hollow" => shell,
                    "Walls" => ex || ez,
                    "Ceiling" => y == maxY,
                    "Frame" => edge,
                    "Pillars" => ex && ez,
                    "Checkerboard" => checker,
                    _ => false
                };
                if (!write || (action == "Replace" && !occupied)) continue;
                if (SetVoxelChanged(cell, SelectedBlock)) changedCells.Add(cell);
            }
        }
        RefreshChunksForCells(changedCells);
        ScheduleAutosave();
        ShowStatus($"Applied {action.ToLowerInvariant()} to selection.");
    }

    private void ClearWorld_Click(object sender, RoutedEventArgs e)
    {
        if (_voxels.Count == 0 && _smallVoxels.Count == 0) return;
        PushUndo(); ClearVoxelData(); RebuildWorldVisuals(); ScheduleAutosave(); ShowStatus("Build cleared.");
    }

}
