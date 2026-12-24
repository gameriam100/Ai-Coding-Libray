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
    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void SetPreviewGeometry(float[] vertices)
    {
        // Preview meshes are rebuilt only when the actual vertex geometry changes.
        // This avoids re-uploading identical overlay buffers after unrelated edits.
        if (vertices.AsSpan().SequenceEqual(_lastPreviewGeometryVertices))
            return;

        _lastPreviewGeometryVertices = vertices;
        bool hasGeometry = vertices.Length > 0;
        if (!hasGeometry && !_previewGeometryActive)
            return;

        _previewGeometryActive = hasGeometry;
        _renderBackend.SetPreviewSurfaces(vertices);
        RequestViewportRender();
    }

    private void ClearPreviewGeometry()
    {
        SetPreviewGeometry(Array.Empty<float>());
    }

    private float[] BuildSmallPreviewSurfaceVertices(MicroCell cell, Color color)
    {
        const float size = 1f / 16f;
        const float epsilon = 0.0015f;
        float x0 = cell.X * size - epsilon;
        float y0 = cell.Y * size - epsilon;
        float z0 = cell.Z * size - epsilon;
        float x1 = (cell.X + 1) * size + epsilon;
        float y1 = (cell.Y + 1) * size + epsilon;
        float z1 = (cell.Z + 1) * size + epsilon;
        Point3D[] corners =
        [
            new(x0,y0,z0), new(x1,y0,z0), new(x1,y1,z0), new(x0,y1,z0),
            new(x0,y0,z1), new(x1,y0,z1), new(x1,y1,z1), new(x0,y1,z1)
        ];
        int[] edges = [0,1,1,2,2,3,3,0,4,5,5,6,6,7,7,4,0,4,1,5,2,6,3,7];
        var vertices = new List<float>(edges.Length / 2 * 24 * 7);
        Point3D center = new((cell.X + 0.5) * size, (cell.Y + 0.5) * size, (cell.Z + 0.5) * size);
        double width = Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, size * 0.15, 2.0);
        for (int i = 0; i < edges.Length; i += 2)
            AppendThickPreviewEdge(vertices, corners[edges[i]], corners[edges[i + 1]], color, width);
        return vertices.ToArray();
    }


    private float[] BuildSmallPreviewSurfaceVertices(
        HashSet<MicroCell> validCells,
        HashSet<MicroCell> invalidCells,
        HashSet<MicroCell> warningCells,
        bool includeInternalCellEdges = false)
    {
        var allCells = new HashSet<MicroCell>(validCells);
        allCells.UnionWith(invalidCells);
        allCells.UnionWith(warningCells);
        if (allCells.Count == 0) return Array.Empty<float>();

        var edges = new Dictionary<
            (int Ax, int Ay, int Az, int Bx, int By, int Bz),
            (Point3D A, Point3D B, Color Color, int Priority)>();
        var faces = CubeFaces();
        const double size = 1.0 / 16.0;
        foreach (MicroCell cell in allCells)
        {
            Color color = invalidCells.Contains(cell)
                ? PreviewInvalidColor
                : warningCells.Contains(cell) ? PreviewWarningColor : PreviewValidColor;
            int priority = invalidCells.Contains(cell) ? 2 : warningCells.Contains(cell) ? 1 : 0;
            for (int faceIndex = 0; faceIndex < faces.Length; faceIndex++)
            {
                MicroCell neighbor = faceIndex switch
                {
                    0 => new MicroCell(cell.X, cell.Y + 1, cell.Z),
                    1 => new MicroCell(cell.X, cell.Y - 1, cell.Z),
                    2 => new MicroCell(cell.X + 1, cell.Y, cell.Z),
                    3 => new MicroCell(cell.X - 1, cell.Y, cell.Z),
                    4 => new MicroCell(cell.X, cell.Y, cell.Z + 1),
                    _ => new MicroCell(cell.X, cell.Y, cell.Z - 1)
                };
                if (!includeInternalCellEdges && allCells.Contains(neighbor)) continue;

                var face = faces[faceIndex];
                Point3D a = new((cell.X + face.A.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.A.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.A.Z + face.Normal.Z * 0.003) * size);
                Point3D b = new((cell.X + face.B.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.B.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.B.Z + face.Normal.Z * 0.003) * size);
                Point3D c = new((cell.X + face.C.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.C.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.C.Z + face.Normal.Z * 0.003) * size);
                Point3D d = new((cell.X + face.D.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.D.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.D.Z + face.Normal.Z * 0.003) * size);
                AddEdge(a, b, color, priority);
                AddEdge(b, c, color, priority);
                AddEdge(c, d, color, priority);
                AddEdge(d, a, color, priority);
            }
        }

        var output = new List<float>(edges.Count * 24 * 7);
        double minX = allCells.Min(cell => cell.X), maxX = allCells.Max(cell => cell.X) + 1.0;
        double minY = allCells.Min(cell => cell.Y), maxY = allCells.Max(cell => cell.Y) + 1.0;
        double minZ = allCells.Min(cell => cell.Z), maxZ = allCells.Max(cell => cell.Z) + 1.0;
        Point3D center = new((minX + maxX) * size * 0.5,
            (minY + maxY) * size * 0.5, (minZ + maxZ) * size * 0.5);
        double width = Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, size * 0.15, 2.0);
        foreach (var edge in edges.Values)
            AppendThickPreviewEdge(output, edge.A, edge.B, edge.Color, width);
        return output.ToArray();

        void AddEdge(Point3D a, Point3D b, Color color, int priority)
        {
            int ax = (int)Math.Round(a.X / size), ay = (int)Math.Round(a.Y / size), az = (int)Math.Round(a.Z / size);
            int bx = (int)Math.Round(b.X / size), by = (int)Math.Round(b.Y / size), bz = (int)Math.Round(b.Z / size);
            if (ax > bx || (ax == bx && (ay > by || (ay == by && az > bz))))
            {
                (ax, bx) = (bx, ax);
                (ay, by) = (by, ay);
                (az, bz) = (bz, az);
                (a, b) = (b, a);
            }

            var key = (ax, ay, az, bx, by, bz);
            if (!edges.TryGetValue(key, out var current) || priority > current.Priority)
                edges[key] = (a, b, color, priority);
        }
    }

    private float[] BuildPreviewSurfaceVertices(
        HashSet<Cell> validCells, Color validColor,
        HashSet<Cell> invalidCells, Color invalidColor,
        HashSet<Cell>? warningCells = null, Color? warningColor = null,
        HashSet<Cell>? breakTargetCells = null, Color? breakTargetColor = null,
        bool includeInternalCellEdges = false)
    {
        var allCells = new HashSet<Cell>(validCells);
        allCells.UnionWith(invalidCells);
        if (warningCells is not null) allCells.UnionWith(warningCells);
        if (breakTargetCells is not null) allCells.UnionWith(breakTargetCells);
        if (allCells.Count == 0) return Array.Empty<float>();

        // Emit only exposed edges, keeping the placement validity color attached
        // to each edge so valid, blocked, assisted, and break targets are distinct.
        var edges = new Dictionary<
            (int Ax, int Ay, int Az, int Bx, int By, int Bz),
            (Point3D A, Point3D B, Color Color, int Priority)>();
        var faces = CubeFaces();
        foreach (Cell cell in allCells)
        {
            Color color = validColor;
            int priority = 0;
            if (breakTargetCells?.Contains(cell) == true && breakTargetColor is Color targetColor)
            {
                color = targetColor;
                priority = 3;
            }
            else if (invalidCells.Contains(cell))
            {
                color = invalidColor;
                priority = 2;
            }
            else if (warningCells?.Contains(cell) == true && warningColor is Color assistedColor)
            {
                color = assistedColor;
                priority = 1;
            }

            for (int faceIndex = 0; faceIndex < faces.Length; faceIndex++)
            {
                Cell neighbor = faceIndex switch
                {
                    0 => cell with { Y = cell.Y + 1 },
                    1 => cell with { Y = cell.Y - 1 },
                    2 => cell with { X = cell.X + 1 },
                    3 => cell with { X = cell.X - 1 },
                    4 => cell with { Z = cell.Z + 1 },
                    _ => cell with { Z = cell.Z - 1 }
                };
                if (!includeInternalCellEdges && allCells.Contains(neighbor)) continue;

                var face = faces[faceIndex];
                Point3D a = new(cell.X + face.A.X + face.Normal.X * 0.003,
                    cell.Y + face.A.Y + face.Normal.Y * 0.003,
                    cell.Z + face.A.Z + face.Normal.Z * 0.003);
                Point3D b = new(cell.X + face.B.X + face.Normal.X * 0.003,
                    cell.Y + face.B.Y + face.Normal.Y * 0.003,
                    cell.Z + face.B.Z + face.Normal.Z * 0.003);
                Point3D c = new(cell.X + face.C.X + face.Normal.X * 0.003,
                    cell.Y + face.C.Y + face.Normal.Y * 0.003,
                    cell.Z + face.C.Z + face.Normal.Z * 0.003);
                Point3D d = new(cell.X + face.D.X + face.Normal.X * 0.003,
                    cell.Y + face.D.Y + face.Normal.Y * 0.003,
                    cell.Z + face.D.Z + face.Normal.Z * 0.003);
                AddEdge(a, b, color, priority);
                AddEdge(b, c, color, priority);
                AddEdge(c, d, color, priority);
                AddEdge(d, a, color, priority);
            }
        }

        var output = new List<float>(edges.Count * 24 * 7);
        double minX = allCells.Min(cell => cell.X), maxX = allCells.Max(cell => cell.X) + 1.0;
        double minY = allCells.Min(cell => cell.Y), maxY = allCells.Max(cell => cell.Y) + 1.0;
        double minZ = allCells.Min(cell => cell.Z), maxZ = allCells.Max(cell => cell.Z) + 1.0;
        Point3D center = new((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);
        double width = Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, 0.06, 8.0);
        foreach (var edge in edges.Values)
            AppendThickPreviewEdge(output, edge.A, edge.B, edge.Color, width);
        return output.ToArray();

        void AddEdge(Point3D a, Point3D b, Color color, int priority)
        {
            int ax = (int)Math.Round(a.X), ay = (int)Math.Round(a.Y), az = (int)Math.Round(a.Z);
            int bx = (int)Math.Round(b.X), by = (int)Math.Round(b.Y), bz = (int)Math.Round(b.Z);
            if (ax > bx || (ax == bx && (ay > by || (ay == by && az > bz))))
            {
                (ax, bx) = (bx, ax);
                (ay, by) = (by, ay);
                (az, bz) = (bz, az);
                (a, b) = (b, a);
            }

            var key = (ax, ay, az, bx, by, bz);
            if (!edges.TryGetValue(key, out var current) || priority > current.Priority)
                edges[key] = (a, b, color, priority);
        }

    }

    private double GetConnectedComponentOutlineWidth(ConnectedComponentResult component)
    {
        Point3D center = new(
            (component.MinX + component.MaxX + 1.0) * 0.5,
            (component.MinY + component.MaxY + 1.0) * 0.5,
            (component.MinZ + component.MaxZ + 1.0) * 0.5);
        return Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, 0.06, 8.0);
    }

    private static float[] BuildConnectedGroupOutlinePreviewVertices(
        HashSet<Cell> cells,
        double width,
        CancellationToken cancellationToken)
    {
        if (cells.Count == 0) return Array.Empty<float>();

        // An edge is counted within its face plane. Shared edges between adjacent
        // coplanar exterior faces cancel; edges at real corners/creases remain.
        var faceEdges = new Dictionary<
            (int Axis, int Plane, int Ax, int Ay, int Az, int Bx, int By, int Bz),
            (Cell A, Cell B, int Count)>();
        int processed = 0;

        foreach (Cell cell in cells)
        {
            if ((processed++ & 0x3FF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            int x = cell.X, y = cell.Y, z = cell.Z;
            if (!cells.Contains(cell with { X = x + 1 }))
                AddFace(0, x + 1,
                    new Cell(x + 1, y, z), new Cell(x + 1, y + 1, z),
                    new Cell(x + 1, y + 1, z + 1), new Cell(x + 1, y, z + 1));
            if (!cells.Contains(cell with { X = x - 1 }))
                AddFace(0, x,
                    new Cell(x, y, z), new Cell(x, y, z + 1),
                    new Cell(x, y + 1, z + 1), new Cell(x, y + 1, z));
            if (!cells.Contains(cell with { Y = y + 1 }))
                AddFace(1, y + 1,
                    new Cell(x, y + 1, z), new Cell(x + 1, y + 1, z),
                    new Cell(x + 1, y + 1, z + 1), new Cell(x, y + 1, z + 1));
            if (!cells.Contains(cell with { Y = y - 1 }))
                AddFace(1, y,
                    new Cell(x, y, z), new Cell(x, y, z + 1),
                    new Cell(x + 1, y, z + 1), new Cell(x + 1, y, z));
            if (!cells.Contains(cell with { Z = z + 1 }))
                AddFace(2, z + 1,
                    new Cell(x, y, z + 1), new Cell(x + 1, y, z + 1),
                    new Cell(x + 1, y + 1, z + 1), new Cell(x, y + 1, z + 1));
            if (!cells.Contains(cell with { Z = z - 1 }))
                AddFace(2, z,
                    new Cell(x, y, z), new Cell(x, y + 1, z),
                    new Cell(x + 1, y + 1, z), new Cell(x + 1, y, z));
        }

        var output = new List<float>(Math.Min(faceEdges.Count, 4096) * 24 * 7);
        var emittedEdges = new HashSet<(int Ax, int Ay, int Az, int Bx, int By, int Bz)>();
        int emitted = 0;
        foreach (var entry in faceEdges)
        {
            if ((emitted++ & 0x3FF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            if (entry.Value.Count != 1) continue;
            var key = entry.Key;
            if (!emittedEdges.Add((key.Ax, key.Ay, key.Az, key.Bx, key.By, key.Bz)))
                continue;

            AppendThickPreviewEdge(
                output,
                new Point3D(key.Ax, key.Ay, key.Az),
                new Point3D(key.Bx, key.By, key.Bz),
                PreviewValidColor,
                width);
        }
        return output.ToArray();

        void AddFace(int axis, int plane, Cell a, Cell b, Cell c, Cell d)
        {
            AddEdge(axis, plane, a, b);
            AddEdge(axis, plane, b, c);
            AddEdge(axis, plane, c, d);
            AddEdge(axis, plane, d, a);
        }

        void AddEdge(int axis, int plane, Cell a, Cell b)
        {
            if (a.X > b.X ||
                (a.X == b.X && (a.Y > b.Y ||
                (a.Y == b.Y && a.Z > b.Z))))
                (a, b) = (b, a);

            var key = (axis, plane, a.X, a.Y, a.Z, b.X, b.Y, b.Z);
            if (faceEdges.TryGetValue(key, out var current))
                faceEdges[key] = (current.A, current.B, current.Count + 1);
            else
                faceEdges[key] = (a, b, 1);
        }
    }

    private static void AppendThickPreviewEdge(List<float> output, Point3D start, Point3D end, Color color, double width)
    {
        Vector3D delta = end - start;
        int axis = Math.Abs(delta.X) >= Math.Abs(delta.Y) && Math.Abs(delta.X) >= Math.Abs(delta.Z)
            ? 0
            : Math.Abs(delta.Y) >= Math.Abs(delta.Z) ? 1 : 2;
        int uAxis = axis == 0 ? 1 : 0;
        int vAxis = axis == 2 ? 1 : 2;
        double half = Math.Max(0.0005, width * 0.5);
        (double U, double V)[] corners =
        [
            (-half, -half), (half, -half), (half, half), (-half, half)
        ];

        Point3D Offset(Point3D point, double u, double v)
        {
            double x = point.X, y = point.Y, z = point.Z;
            if (uAxis == 0) x += u; else if (uAxis == 1) y += u; else z += u;
            if (vAxis == 0) x += v; else if (vAxis == 1) y += v; else z += v;
            return new Point3D(x, y, z);
        }

        for (int side = 0; side < 4; side++)
        {
            var first = corners[side];
            var second = corners[(side + 1) & 3];
            Point3D a = Offset(start, first.U, first.V);
            Point3D b = Offset(end, first.U, first.V);
            Point3D c = Offset(end, second.U, second.V);
            Point3D d = Offset(start, second.U, second.V);
            AddVertex(a); AddVertex(b); AddVertex(c);
            AddVertex(a); AddVertex(c); AddVertex(d);
        }

        void AddVertex(Point3D point)
        {
            output.Add((float)point.X);
            output.Add((float)point.Y);
            output.Add((float)point.Z);
            output.Add(color.R / 255f);
            output.Add(color.G / 255f);
            output.Add(color.B / 255f);
            output.Add(color.A / 255f);
        }
    }

    private void ModeLabelText(bool valid)
    {
        // The validity state is shown through the preview color; keep the coordinate pill minimal.
    }

    private bool InBounds(Cell cell) => _isBuildingCustomBlock
        ? cell.X >= 0 && cell.X < 16 && cell.Y >= 0 && cell.Y < 16 && cell.Z >= 0 && cell.Z < 16
        : Math.Abs((long)cell.X) <= MaxHorizontalBlockCoordinate &&
          cell.Y >= 0 && cell.Y < WorldHeight &&
          Math.Abs((long)cell.Z) <= MaxHorizontalBlockCoordinate;

    private bool IsPlayerIntersectingMicroCell(MicroCell cell)
    {
        if (!_isInteractive || _noClip) return false;
        const double microSize = 1.0 / 16.0;
        double radius = PlayerWidth / 2;
        double feet = _cameraEye.Y - PlayerEyeHeight;
        double head = feet + PlayerHeight;
        double left = cell.X * microSize, bottom = cell.Y * microSize, back = cell.Z * microSize;
        return left + microSize > _cameraEye.X - radius + 0.0001 &&
               left < _cameraEye.X + radius - 0.0001 &&
               bottom + microSize > feet + 0.0001 &&
               bottom < head - 0.0001 &&
               back + microSize > _cameraEye.Z - radius + 0.0001 &&
               back < _cameraEye.Z + radius - 0.0001;
    }

    private bool IsPlayerIntersecting(Cell cell)
    {
        if (!_isInteractive || _noClip) return false;
        double radius = PlayerWidth / 2;
        double feet = _cameraEye.Y - PlayerEyeHeight;
        double head = feet + PlayerHeight;
        return cell.X + 1 > _cameraEye.X - radius + 0.0001 && cell.X < _cameraEye.X + radius - 0.0001 &&
               cell.Y + 1 > feet + 0.0001 && cell.Y < head - 0.0001 &&
               cell.Z + 1 > _cameraEye.Z - radius + 0.0001 && cell.Z < _cameraEye.Z + radius - 0.0001;
    }

    private bool IsFullBlockOccupied(Cell cell) =>
        InBounds(cell) && _collisionOccupancy.IsOccupied(cell);

    private bool CanPlaceCell(Cell cell) =>
        InBounds(cell) && !_collisionOccupancy.IsOccupied(cell) && !IsPlayerIntersecting(cell);

    private string GetPlacementBlockerMessage(Cell cell)
    {
        if (!InBounds(cell)) return $"Cannot place at {cell.X}, {cell.Y}, {cell.Z}: outside the build area.";
        if (_brushMode == "Paint") return "Paint mode only changes existing blocks. Switch Brush Mode to Vanilla to stack or add blocks.";
        if (_collisionOccupancy.IsOccupied(cell)) return $"Cannot place at {cell.X}, {cell.Y}, {cell.Z}: that cell is already occupied. Aim at the top face to stack.";
        if (IsPlayerIntersecting(cell)) return "Cannot place inside the player. Move away from the target or leave Play mode.";
        return $"Placement was blocked at {cell.X}, {cell.Y}, {cell.Z}. Check the brush and selection settings.";
    }

}
