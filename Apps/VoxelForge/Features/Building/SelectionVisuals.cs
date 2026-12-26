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
            // Structure mode only shows the box to be saved: it has no handles.
            foreach (SelectionHandleDescriptor descriptor in _editorMode == "Structures"
                         ? [] : GetSelectionHandleDescriptors())
            {
                if (descriptor.Kind == "resize")
                {
                    Color color = descriptor.Axis switch
                    {
                        "x" => Color.FromRgb(239, 68, 68),
                        "y" => Color.FromRgb(22, 163, 74),
                        _ => Color.FromRgb(37, 99, 235)
                    };
                    double handleSize = descriptor.Scale * 44.0;
                    AddWireCube(vertices, descriptor.Start, handleSize, color);
                    AddWireCube(vertices, descriptor.End, handleSize, color);
                }
                else
                {
                    AddWireCube(vertices, descriptor.Origin, descriptor.Scale * 36.0, Color.FromRgb(45, 212, 191));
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
        var output = new List<float>(6 * 6 * 7 * 8);
        AddBox(p, Color.FromArgb(24, 56, 189, 248));

        // Solid resize grips and centre move grip, so they are easy to see and aim at.
        foreach (SelectionHandleDescriptor descriptor in GetSelectionHandleDescriptors())
        {
            if (descriptor.Kind == "resize")
            {
                Color color = descriptor.Axis switch
                {
                    "x" => Color.FromArgb(210, 239, 68, 68),
                    "y" => Color.FromArgb(210, 22, 163, 74),
                    _ => Color.FromArgb(210, 37, 99, 235)
                };
                AddCube(descriptor.Start, descriptor.Scale * 44.0, color);
                AddCube(descriptor.End, descriptor.Scale * 44.0, color);
            }
            else
            {
                AddCube(descriptor.Origin, descriptor.Scale * 36.0, Color.FromArgb(210, 45, 212, 191));
            }
        }
        return output.ToArray();

        void AddCube(Point3D c, double size, Color color)
        {
            double h = size * 0.5;
            AddBox(
            [
                new(c.X-h,c.Y-h,c.Z-h), new(c.X+h,c.Y-h,c.Z-h), new(c.X+h,c.Y+h,c.Z-h), new(c.X-h,c.Y+h,c.Z-h),
                new(c.X-h,c.Y-h,c.Z+h), new(c.X+h,c.Y-h,c.Z+h), new(c.X+h,c.Y+h,c.Z+h), new(c.X-h,c.Y+h,c.Z+h)
            ], color);
        }

        void AddBox(Point3D[] corners, Color color)
        {
            foreach (var face in faces)
            {
                Add(corners[face[0]], color); Add(corners[face[1]], color); Add(corners[face[2]], color);
                Add(corners[face[0]], color); Add(corners[face[2]], color); Add(corners[face[3]], color);
            }
        }

        void Add(Point3D point, Color color)
        {
            output.Add((float)point.X); output.Add((float)point.Y); output.Add((float)point.Z);
            output.Add(color.R / 255f); output.Add(color.G / 255f); output.Add(color.B / 255f); output.Add(color.A / 255f);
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
        double extension = pixelScale * 32.0;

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
        double nearestMoveDistance = 36.0;
        SelectionHandleHit? nearestResize = null;
        double nearestResizeDistance = 36.0;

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
            // An axis seen end-on projects to almost nothing and would jump many blocks per pixel.
            if (axis.Length < 24.0)
                axis = axis.Length > 1.0 ? axis * (24.0 / axis.Length) : new Vector(0, -24);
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

}
