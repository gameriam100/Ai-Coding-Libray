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
        if (_selectionPickMode == 1)
        {
            _selectionA = cell;
            _selectionB = null;
            _selectionPickMode = 0;
            ShowStatus($"Pos 1 set: {cell.X}, {cell.Y}, {cell.Z}.");
        }
        else if (_selectionPickMode == 2)
        {
            if (_selectionA is null)
            {
                ShowStatus("Pick Position 1 before Position 2.");
                _selectionPickMode = 0;
            }
            else
            {
                _selectionB = cell;
                _selectionPickMode = 0;
            }
        }
        else if (_selectionA is null || _selectionB is not null)
        {
            _selectionA = cell;
            _selectionB = null;
        }
        else
        {
            _selectionB = cell;
        }

        if (_selectionA is Cell first && _selectionB is Cell second)
        {
            int sx = Math.Abs(first.X - second.X) + 1;
            int sy = Math.Abs(first.Y - second.Y) + 1;
            int sz = Math.Abs(first.Z - second.Z) + 1;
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
        UpdateSelectionInfo();
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        FocusViewportForPointerInput();
    }

    private void PickCornerB_Click(object sender, RoutedEventArgs e)
    {
        _selectionPickMode = 2;
        UpdateSelectionInfo();
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        FocusViewportForPointerInput();
    }

    private void CancelSelectionPick_Click(object sender, RoutedEventArgs e) => CancelSelectionPick();

    private void CancelSelectionPick()
    {
        _selectionPickMode = 0;
        UpdateSelectionInfo();
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        ShowStatus("Selection corner picking cancelled.");
    }

    private void UpdateSelectionPickBanner()
    {
        if (SelectionPickBanner is not null) SelectionPickBanner.Visibility = Visibility.Collapsed;
    }

    private void SelectionMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SetSelectionModeEnabled(SelectionModeBox.IsChecked == true, save: true);
    }

    private void ApplySelectionModeLayout()
    {
        if (SectionSelection is not null)
            SectionSelection.Visibility = _selectionModeEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectionActionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !_editorStateInitialized) return;
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void UpdateSelectionActionDescription() { }

    private void UpdateSelectionOperationPreview(Cell? hoveredCell)
    {
        if (!_selectionVisible)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }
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

        Cell firstCorner = start.Value;
        Cell secondCorner = end.Value;
        string action = (SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill";
        string signature = $"selection-outer:{firstCorner.X},{firstCorner.Y},{firstCorner.Z}:{secondCorner.X},{secondCorner.Y},{secondCorner.Z}|{action}|{_selectionPickMode}";
        if (signature == _lastPreviewSignature) return;
        _lastPreviewSignature = signature;
        SetPreviewGeometry(BuildSelectionOutlinePreviewVertices(firstCorner, secondCorner));

        long sizeX = Math.Abs((long)firstCorner.X - secondCorner.X) + 1;
        long sizeY = Math.Abs((long)firstCorner.Y - secondCorner.Y) + 1;
        long sizeZ = Math.Abs((long)firstCorner.Z - secondCorner.Z) + 1;
        long volume = sizeX * sizeY * sizeZ;
        CoordinatesLabel.Text = $"{action.ToUpperInvariant()} · {sizeX}×{sizeY}×{sizeZ} · {volume:N0} BLOCKS";
        ModeLabelText(true);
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
        if (_selectionPickMode == 1)
        {
            SelectionInfoLabel.Text = "Pick Position 1 · Right-click a block";
            return;
        }
        if (_selectionPickMode == 2)
        {
            SelectionInfoLabel.Text = "Pick Position 2 · Right-click a block";
            return;
        }
        if (_selectionA is not Cell a || _selectionB is not Cell b)
        {
            SelectionInfoLabel.Text = _selectionA is null
                ? "Choose Position 1 to start"
                : "Choose Position 2 to finish";
            return;
        }
        int sx = Math.Abs(a.X - b.X) + 1, sy = Math.Abs(a.Y - b.Y) + 1, sz = Math.Abs(a.Z - b.Z) + 1;
        SelectionInfoLabel.Text = $"Pos 2 · {sx} × {sy} × {sz}";
    }

    private void UpdateSelectionVisual()
    {
        var vertices = new List<float>(256);
        static void AddVertex(List<float> output, Point3D p, Color color)
        {
            output.Add((float)p.X); output.Add((float)p.Y); output.Add((float)p.Z);
            output.Add(color.R / 255f); output.Add(color.G / 255f); output.Add(color.B / 255f); output.Add(color.A / 255f);
        }
        static void AddLine(List<float> output, Point3D a, Point3D b, Color color)
        {
            AddVertex(output, a, color);
            AddVertex(output, b, color);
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
            for (int i = 0; i < edges.Length; i += 2)
                AddLine(output, p[edges[i]], p[edges[i + 1]], color);
        }

        if (_selectionVisible && _selectionA is Cell a && _selectionB is Cell b && IsSelectionToolActive())
        {
            foreach (SelectionHandleDescriptor descriptor in GetSelectionHandleDescriptors())
            {
                if (descriptor.Kind == "resize")
                {
                    Color color = descriptor.Axis switch
                    {
                        "x" => Color.FromRgb(239, 68, 68),
                        "y" => Color.FromRgb(22, 163, 74),
                        _ => Color.FromRgb(37, 99, 235)
                    };
                    double handleSize = descriptor.Scale * 30.0;
                    AddWireCube(vertices, descriptor.Start, handleSize, color);
                    AddWireCube(vertices, descriptor.End, handleSize, color);
                }
                else
                {
                    AddWireCube(vertices, descriptor.Origin, descriptor.Scale * 28.0, Color.FromRgb(45, 212, 191));
                }
            }
            SetPreviewGeometry(BuildSelectionOutlinePreviewVertices(a, b));
        }
        else if (IsSelectionToolActive())
        {
            SetPreviewGeometry(Array.Empty<float>());
        }

        if (_activeTab == "attributes")
        {
            foreach (Cell cell in _attributeSelectedBlocks.Take(512))
                AddWireCube(vertices, new Point3D(cell.X + 0.5, cell.Y + 0.5, cell.Z + 0.5),
                    1.04, Color.FromArgb(240, 250, 204, 21));
        }
        _renderBackend.SetOverlayLines(vertices.ToArray());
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
        Color fill = Color.FromArgb(24, 56, 189, 248);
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
        if (!_selectionVisible || _selectionA is not Cell a || _selectionB is not Cell b || !IsSelectionToolActive())
            return result;

        double minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X) + 1.0;
        double minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y) + 1.0;
        double minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z) + 1.0;
        Point3D center = new((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);
        double pixelScale = GetWorldUnitsPerScreenPixel(center);
        double extension = pixelScale * 20.0;

        result.Add(new SelectionHandleDescriptor("resize", "x", center,
            new Point3D(minX - extension, center.Y, center.Z),
            new Point3D(maxX + extension, center.Y, center.Z), pixelScale));
        result.Add(new SelectionHandleDescriptor("resize", "y", center,
            new Point3D(center.X, minY - extension, center.Z),
            new Point3D(center.X, maxY + extension, center.Z), pixelScale));
        result.Add(new SelectionHandleDescriptor("resize", "z", center,
            new Point3D(center.X, center.Y, minZ - extension),
            new Point3D(center.X, center.Y, maxZ + extension), pixelScale));

        result.Add(new SelectionHandleDescriptor("move", "", center, center, center, pixelScale));
        result.Add(new SelectionHandleDescriptor("move", "", new Point3D(minX + (maxX - minX) * 0.25, center.Y, center.Z), center, center, pixelScale));
        result.Add(new SelectionHandleDescriptor("move", "", new Point3D(minX + (maxX - minX) * 0.75, center.Y, center.Z), center, center, pixelScale));
        result.Add(new SelectionHandleDescriptor("move", "", new Point3D(center.X, minY + (maxY - minY) * 0.25, center.Z), center, center, pixelScale));
        result.Add(new SelectionHandleDescriptor("move", "", new Point3D(center.X, minY + (maxY - minY) * 0.75, center.Z), center, center, pixelScale));
        result.Add(new SelectionHandleDescriptor("move", "", new Point3D(center.X, center.Y, minZ + (maxZ - minZ) * 0.25), center, center, pixelScale));
        result.Add(new SelectionHandleDescriptor("move", "", new Point3D(center.X, center.Y, minZ + (maxZ - minZ) * 0.75), center, center, pixelScale));
        return result;
    }

    private double GetWorldUnitsPerScreenPixel(Point3D world)
    {
        double viewportWidth = Math.Max(1.0, RendererViewportWidthDip);
        if (CurrentCamera is PerspectiveCamera perspective)
        {
            Vector3D forward = perspective.LookDirection;
            if (forward.LengthSquared < 1e-10) return 0.01;
            forward.Normalize();
            double depth = Math.Max(0.01, Vector3D.DotProduct(world - perspective.Position, forward));
            double horizontalSpan = 2.0 * depth * Math.Tan(perspective.FieldOfView * Math.PI / 360.0);
            return Math.Clamp(horizontalSpan / viewportWidth, 0.0005, 10.0);
        }
        if (CurrentCamera is OrthographicCamera orthographic)
            return Math.Clamp(orthographic.Width / viewportWidth, 0.0005, 10.0);
        return 0.01;
    }

    private double GetSelectionHandleScale(Point3D center) => GetWorldUnitsPerScreenPixel(center);

    private float[] BuildSelectionOutlinePreviewVertices(Cell a, Cell b)
    {
        double x0 = Math.Min(a.X, b.X) - 0.025, x1 = Math.Max(a.X, b.X) + 1.025;
        double y0 = Math.Min(a.Y, b.Y) - 0.025, y1 = Math.Max(a.Y, b.Y) + 1.025;
        double z0 = Math.Min(a.Z, b.Z) - 0.025, z1 = Math.Max(a.Z, b.Z) + 1.025;
        Point3D[] corners =
        [
            new(x0,y0,z0), new(x1,y0,z0), new(x1,y1,z0), new(x0,y1,z0),
            new(x0,y0,z1), new(x1,y0,z1), new(x1,y1,z1), new(x0,y1,z1)
        ];
        int[] edges = [0,1,1,2,2,3,3,0,4,5,5,6,6,7,7,4,0,4,1,5,2,6,3,7];
        Point3D center = new((x0 + x1) * 0.5, (y0 + y1) * 0.5, (z0 + z1) * 0.5);
        double width = Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, 0.06, 8.0);
        var output = new List<float>(edges.Length / 2 * 24 * 7);
        for (int i = 0; i < edges.Length; i += 2)
            AppendThickPreviewEdge(output, corners[edges[i]], corners[edges[i + 1]], PreviewValidColor, width);
        return output.ToArray();
    }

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

    private static Vector3D AxisVector(string axis) => axis switch
    {
        "x" => new Vector3D(1, 0, 0),
        "y" => new Vector3D(0, 1, 0),
        _ => new Vector3D(0, 0, 1)
    };

    private SelectionHandleHit? HitSelectionHandle(Point point)
    {
        SelectionHandleHit? nearestMove = null;
        double nearestMoveDistance = 30.0;
        SelectionHandleHit? nearestResize = null;
        double nearestResizeDistance = 30.0;

        foreach (SelectionHandleDescriptor descriptor in GetSelectionHandleDescriptors())
        {
            if (descriptor.Kind == "move")
            {
                Point? handleScreen = ProjectWorldPoint(descriptor.Origin);
                if (handleScreen is null) continue;
                double distance = (point - handleScreen.Value).Length;
                if (distance >= nearestMoveDistance) continue;
                nearestMoveDistance = distance;
                nearestMove = new SelectionHandleHit("move", "", 0, new Vector(), 1);
                continue;
            }

            Point? start = ProjectWorldPoint(descriptor.Start);
            Point? end = ProjectWorldPoint(descriptor.End);
            Point? origin = ProjectWorldPoint(descriptor.Origin);
            if (start is null || end is null || origin is null) continue;
            double startDistance = (point - start.Value).Length;
            double endDistance = (point - end.Value).Length;
            double distanceToGrip = Math.Min(startDistance, endDistance);
            if (distanceToGrip >= nearestResizeDistance) continue;

            int side = startDistance <= endDistance ? -1 : 1;
            Point? positiveAxis = ProjectWorldPoint(descriptor.Origin + AxisVector(descriptor.Axis));
            Vector axis = positiveAxis is not null
                ? positiveAxis.Value - origin.Value
                : end.Value - start.Value;
            nearestResizeDistance = distanceToGrip;
            nearestResize = new SelectionHandleHit("resize", descriptor.Axis, side, axis,
                Math.Max(axis.LengthSquared, 0.1));
        }

        if (nearestResize is not null && nearestResizeDistance <= nearestMoveDistance)
            return nearestResize;
        if (nearestMove is not null)
            return nearestMove;
        return IsPointerInsideSelectionBounds(point)
            ? new SelectionHandleHit("move", "", 0, new Vector(), 1)
            : null;
    }

    private bool IsPointerInsideSelectionBounds(Point point)
    {
        if (!_selectionVisible || _selectionA is not Cell a || _selectionB is not Cell b) return false;
        Ray3D? ray = GetRay(point);
        if (ray is null) return false;

        double minimumX = Math.Min(a.X, b.X), maximumX = Math.Max(a.X, b.X) + 1.0;
        double minimumY = Math.Min(a.Y, b.Y), maximumY = Math.Max(a.Y, b.Y) + 1.0;
        double minimumZ = Math.Min(a.Z, b.Z), maximumZ = Math.Max(a.Z, b.Z) + 1.0;
        double enter = 0.0, exit = double.PositiveInfinity;
        return Intersect(ray.Value.Origin.X, ray.Value.Direction.X, minimumX, maximumX) &&
               Intersect(ray.Value.Origin.Y, ray.Value.Direction.Y, minimumY, maximumY) &&
               Intersect(ray.Value.Origin.Z, ray.Value.Direction.Z, minimumZ, maximumZ) &&
               exit >= Math.Max(0.0, enter);

        bool Intersect(double origin, double direction, double min, double max)
        {
            if (Math.Abs(direction) < 1e-10) return origin >= min && origin <= max;
            double near = (min - origin) / direction;
            double far = (max - origin) / direction;
            if (near > far) (near, far) = (far, near);
            enter = Math.Max(enter, near);
            exit = Math.Min(exit, far);
            return enter <= exit;
        }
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
        if (sx.LengthSquared < 0.1) sx = new Vector(48, 0);
        if (sz.LengthSquared < 0.1) sz = new Vector(0, 48);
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
        if (_isInteractive)
        {
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
        }
        FocusViewportForPointerInput();
    }

    private void ApplySelectionHandleDragDelta(Vector delta)
    {
        if (_selectionDrag is null) return;
        _selectionDragTotal += delta;
        UpdateSelectionHandleDrag(_selectionDragTotal);
    }

    private void EndSelectionHandleDrag()
    {
        if (_selectionDrag is null) return;
        _selectionDrag = null;
        _selectionDragTotal = new Vector();
        UpdateSelectionVisual();
        ScheduleAutosave();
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
            int steps = (int)Math.Round(Dot2D(mouseDelta, drag.ScreenAxis) / drag.AxisLengthSquared);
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
