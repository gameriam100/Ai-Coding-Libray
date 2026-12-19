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
        if (_selectionPickMode == 0) _selectionPickMode = _selectionA is null ? 1 : 2;
        if (_selectionPickMode == 1)
        {
            _selectionA = cell;
            _selectionPickMode = _selectionB is null ? 2 : 0;
            ShowStatus(_selectionPickMode == 2 ? "Corner A set. Pick corner B." : "Corner A updated.");
        }
        else
        {
            _selectionB = cell;
            _selectionPickMode = 0;
            ShowStatus("Corner B set. Selection complete.");
        }
        UpdateSelectionInfo();
        UpdateSelectionVisual();
        UpdateSelectionPickBanner();
    }

    private void PickCornerA_Click(object sender, RoutedEventArgs e)
    {
        _selectionPickMode = 1;
        UpdateSelectionPickBanner();
        OpenGlViewport.Focus();
    }

    private void PickCornerB_Click(object sender, RoutedEventArgs e)
    {
        _selectionPickMode = 2;
        UpdateSelectionPickBanner();
        OpenGlViewport.Focus();
    }

    private void CancelSelectionPick_Click(object sender, RoutedEventArgs e) => CancelSelectionPick();

    private void CancelSelectionPick()
    {
        _selectionPickMode = 0;
        UpdateSelectionPickBanner();
        ShowStatus("Selection corner picking cancelled.");
    }

    private void UpdateSelectionPickBanner()
    {
        if (SelectionPickBanner is null || SelectionPickText is null) return;
        SelectionPickBanner.Visibility = _selectionPickMode == 0 ? Visibility.Collapsed : Visibility.Visible;
        SelectionPickText.Text = _selectionPickMode == 1
            ? "PICK CORNER A — Right-click a block in the viewport"
            : "PICK CORNER B — Right-click a block in the viewport";
    }

    private void SelectionActionBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionActionDescription();

    private void UpdateSelectionActionDescription()
    {
        if (SelectionActionBox is null || SelectionActionDescription is null) return;
        string action = (SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill";
        SelectionActionDescription.Text = action switch
        {
            "Fill" => "Fills every block position inside the selected volume with the current block.",
            "Hollow" => "Fills only the outer shell, leaving the interior empty.",
            "Replace" => "Replaces existing blocks inside the selection without filling empty cells.",
            "Walls" => "Builds the two opposite side walls along the X/Z perimeter.",
            "Ceiling" => "Fills the top layer of the selected volume.",
            "Frame" => "Builds the twelve edges around the selected volume.",
            "Pillars" => "Builds vertical corner pillars at the four X/Z corners.",
            "Checkerboard" => "Fills alternating positions in a three-dimensional checker pattern.",
            "Clear" => "Removes all blocks inside the selected volume.",
            _ => "Applies the selected operation to the bounded selection."
        };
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
    }

    private void UpdateSelectionInfo()
    {
        if (SelectionInfoLabel is null) return;
        if (_selectionA is null || _selectionB is null)
        {
            SelectionInfoLabel.Text = $"A: {_selectionA?.ToString() ?? "—"}   B: {_selectionB?.ToString() ?? "—"}";
            return;
        }
        var a = _selectionA.Value; var b = _selectionB.Value;
        int sx = Math.Abs(a.X - b.X) + 1, sy = Math.Abs(a.Y - b.Y) + 1, sz = Math.Abs(a.Z - b.Z) + 1;
        SelectionInfoLabel.Text = $"{sx} × {sy} × {sz}  ({(long)sx * sy * sz:N0} cells)";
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
        float[] lineVertices = vertices.ToArray();
        _renderBackend.SetOverlayLines(lineVertices);
        _renderBackend.SetSelectionFill(BuildSelectionFillVertices());
        OpenGlViewport?.InvalidateVisual();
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
        if (CurrentCamera is not Camera camera || OpenGlViewport.ActualWidth <= 0 || OpenGlViewport.ActualHeight <= 0) return null;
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
            double aspect = OpenGlViewport.ActualWidth / OpenGlViewport.ActualHeight;
            double scale = Math.Tan(p.FieldOfView * Math.PI / 360.0);
            // Match the horizontal-FOV projection used by the OpenGL renderer.
            double nx = Vector3D.DotProduct(relative, right) / (depth * scale);
            double ny = Vector3D.DotProduct(relative, trueUp) * aspect / (depth * scale);
            return new Point((nx + 1) * 0.5 * OpenGlViewport.ActualWidth, (1 - ny) * 0.5 * OpenGlViewport.ActualHeight);
        }
        if (camera is OrthographicCamera o)
        {
            double aspect = OpenGlViewport.ActualWidth / OpenGlViewport.ActualHeight;
            double nx = Vector3D.DotProduct(relative, right) / (o.Width / 2.0);
            double ny = Vector3D.DotProduct(relative, trueUp) / (o.Width / (2.0 * aspect));
            return new Point((nx + 1) * 0.5 * OpenGlViewport.ActualWidth, (1 - ny) * 0.5 * OpenGlViewport.ActualHeight);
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
                "Fill" => true,
                "Clear" => true,
                "Replace" => occupied,
                "Hollow" => shell,
                "Walls" => ex || ez,
                "Ceiling" => y == maxY,
                "Frame" => edge,
                "Pillars" => ex && ez,
                "Checkerboard" => checker,
                _ => false
            };
            if (!write) continue;
            if (action == "Clear")
            {
                if (RemoveVoxel(cell)) changedCells.Add(cell);
            }
            else if (action == "Replace" && !occupied) continue;
            else if (action != "Replace" || occupied)
            {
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
