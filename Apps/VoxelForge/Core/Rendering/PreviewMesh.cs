using System;
using System.Collections.Generic;
using System.Threading;

namespace VoxelForge.Native;

internal readonly record struct PreviewColor(float R, float G, float B, float A = 1f);

/// <summary>One line of a preview, in world units. Capped bars never get wider than
/// <see cref="PreviewMesh.MaximumWidth"/>.</summary>
internal readonly record struct PreviewEdge(
    float Ax, float Ay, float Az, float Bx, float By, float Bz, PreviewColor Color, float Scale = 1f, bool Capped = true)
{
    public PreviewEdge Moved(float x, float y, float z) =>
        this with { Ax = Ax + x, Ay = Ay + y, Az = Az + z, Bx = Bx + x, By = By + y, Bz = Bz + z };
}

/// <summary>A see-through face: four corners in order, and the side it is seen from.</summary>
internal readonly record struct PreviewQuad(
    float Ax, float Ay, float Az, float Bx, float By, float Bz,
    float Cx, float Cy, float Cz, float Dx, float Dy, float Dz,
    byte Axis, sbyte Sign, PreviewColor Color);

/// <summary>
/// The camera as the preview needs it. <see cref="UnitsPerPixel"/> is world units per
/// screen pixel (at 100 % scaling), per unit of depth unless the view is parallel.
/// </summary>
internal readonly record struct PreviewView(
    double EyeX, double EyeY, double EyeZ,
    double ForwardX, double ForwardY, double ForwardZ,
    double UnitsPerPixel, bool Parallel = false);

/// <summary>
/// Turns preview lines and faces into triangles for one view. Vertices are
/// x, y, z, r, g, b, a; every three make a triangle.
/// </summary>
internal static class PreviewMesh
{
    public const double Pixels = 3.0;
    public const double MaximumWidth = 0.03;
    private const double MaximumWidthUncapped = 8.0;
    /// <summary>Longer lines are cut, so that the cap holds along them too.</summary>
    private const double LongestPiece = 4.0;

    /// <summary>The width in world units of a bar that passes through this point.</summary>
    public static double Width(double x, double y, double z, in PreviewView view, bool capped = true, float scale = 1f)
    {
        double depth = view.Parallel ? 1.0 : Math.Max(0.01,
            (x - view.EyeX) * view.ForwardX + (y - view.EyeY) * view.ForwardY + (z - view.EyeZ) * view.ForwardZ);
        return Math.Min(Pixels * view.UnitsPerPixel * depth, capped ? MaximumWidth : MaximumWidthUncapped) * scale;
    }

    /// <summary>Faces first, far to near, without those seen from behind; then the bars.</summary>
    public static float[] Build(IReadOnlyList<PreviewEdge> edges, IReadOnlyList<PreviewQuad> faces, in PreviewView view)
    {
        var output = new List<float>(edges.Count * 24 * 7 + faces.Count * 3 * 7);
        AppendFaces(output, faces, view);
        foreach (PreviewEdge edge in edges) AppendBar(output, edge, view);
        return output.ToArray();
    }

    private static void AppendFaces(List<float> output, IReadOnlyList<PreviewQuad> faces, in PreviewView view)
    {
        if (faces.Count == 0) return;
        var order = new int[faces.Count];
        var distance = new double[faces.Count];
        int visible = 0;
        for (int i = 0; i < faces.Count; i++)
        {
            PreviewQuad q = faces[i];
            double toEye = view.Parallel
                ? -(q.Axis == 0 ? view.ForwardX : q.Axis == 1 ? view.ForwardY : view.ForwardZ)
                : q.Axis == 0 ? view.EyeX - q.Ax : q.Axis == 1 ? view.EyeY - q.Ay : view.EyeZ - q.Az;
            if (toEye * q.Sign <= 0) continue;
            double x = (q.Ax + q.Cx) * 0.5 - view.EyeX, y = (q.Ay + q.Cy) * 0.5 - view.EyeY, z = (q.Az + q.Cz) * 0.5 - view.EyeZ;
            order[visible] = i;
            distance[visible++] = view.Parallel
                ? -(x * view.ForwardX + y * view.ForwardY + z * view.ForwardZ)
                : -(x * x + y * y + z * z);
        }
        Array.Sort(distance, order, 0, visible);
        for (int i = 0; i < visible; i++)
        {
            PreviewQuad q = faces[order[i]];
            Add(output, q.Ax, q.Ay, q.Az, q.Color);
            Add(output, q.Bx, q.By, q.Bz, q.Color);
            Add(output, q.Cx, q.Cy, q.Cz, q.Color);
            Add(output, q.Ax, q.Ay, q.Az, q.Color);
            Add(output, q.Cx, q.Cy, q.Cz, q.Color);
            Add(output, q.Dx, q.Dy, q.Dz, q.Color);
        }
    }

    /// <summary>A square bar along the line, as wide at each end as that end's depth asks for.</summary>
    private static void AppendBar(List<float> output, in PreviewEdge edge, in PreviewView view)
    {
        double dx = edge.Bx - edge.Ax, dy = edge.By - edge.Ay, dz = edge.Bz - edge.Az;
        double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (length < 1e-9) return;
        int pieces = (int)Math.Ceiling(length / LongestPiece - 1e-6);
        int axis = Math.Abs(dx) >= Math.Abs(dy) && Math.Abs(dx) >= Math.Abs(dz) ? 0 : Math.Abs(dy) >= Math.Abs(dz) ? 1 : 2;
        for (int piece = 0; piece < pieces; piece++)
        {
            double t0 = (double)piece / pieces, t1 = (double)(piece + 1) / pieces;
            double ax = edge.Ax + dx * t0, ay = edge.Ay + dy * t0, az = edge.Az + dz * t0;
            double bx = edge.Ax + dx * t1, by = edge.Ay + dy * t1, bz = edge.Az + dz * t1;
            double ha = Math.Max(0.0002, Width(ax, ay, az, view, edge.Capped, edge.Scale) * 0.5);
            double hb = Math.Max(0.0002, Width(bx, by, bz, view, edge.Capped, edge.Scale) * 0.5);
            // The line's ends reach half a bar further, so that corners close.
            if (piece == 0) { ax -= dx / length * ha; ay -= dy / length * ha; az -= dz / length * ha; }
            if (piece == pieces - 1) { bx += dx / length * hb; by += dy / length * hb; bz += dz / length * hb; }
            ReadOnlySpan<(int U, int V)> corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)];
            for (int side = 0; side < 4; side++)
            {
                (int u0, int v0) = corners[side];
                (int u1, int v1) = corners[(side + 1) & 3];
                Corner(output, ax, ay, az, axis, u0 * ha, v0 * ha, edge.Color);
                Corner(output, bx, by, bz, axis, u0 * hb, v0 * hb, edge.Color);
                Corner(output, bx, by, bz, axis, u1 * hb, v1 * hb, edge.Color);
                Corner(output, ax, ay, az, axis, u0 * ha, v0 * ha, edge.Color);
                Corner(output, bx, by, bz, axis, u1 * hb, v1 * hb, edge.Color);
                Corner(output, ax, ay, az, axis, u1 * ha, v1 * ha, edge.Color);
            }
        }
    }

    private static void Corner(List<float> output, double x, double y, double z, int axis, double u, double v, PreviewColor color)
    {
        if (axis == 0) { y += u; z += v; }
        else if (axis == 1) { x += u; z += v; }
        else { x += u; y += v; }
        Add(output, (float)x, (float)y, (float)z, color);
    }

    private static void Add(List<float> output, float x, float y, float z, PreviewColor color)
    {
        output.Add(x);
        output.Add(y);
        output.Add(z);
        output.Add(color.R);
        output.Add(color.G);
        output.Add(color.B);
        output.Add(color.A);
    }

    /// <summary>
    /// One outline around a group of cells: an edge shared by two faces of the same plane
    /// is dropped, and edges that follow each other become one line. <paramref name="size"/>
    /// is the edge of a cell in world units.
    /// </summary>
    public static List<PreviewEdge> Outline(IReadOnlySet<Cell> cells, PreviewColor color, float scale = 1f,
        float size = 1f, CancellationToken cancellationToken = default)
    {
        var counts = new Dictionary<(int Axis, int Plane, int Line, int X, int Y, int Z), int>();
        int processed = 0;
        foreach (Cell cell in cells)
        {
            if ((processed++ & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
            for (int axis = 0; axis < 3; axis++)
            for (int side = 0; side < 2; side++)
            {
                if (cells.Contains(Step(cell, axis, side == 0 ? -1 : 1))) continue;
                Cell corner = side == 0 ? cell : Step(cell, axis, 1);
                int u = (axis + 1) % 3, v = (axis + 2) % 3;
                int plane = axis == 0 ? corner.X : axis == 1 ? corner.Y : corner.Z;
                Count(axis, plane, u, corner);
                Count(axis, plane, u, Step(corner, v, 1));
                Count(axis, plane, v, corner);
                Count(axis, plane, v, Step(corner, u, 1));
            }
        }

        // Unit edges by the line they lie on, so that runs can be joined.
        var lines = new Dictionary<(int Line, int U, int V), List<int>>();
        var seen = new HashSet<(int Line, int X, int Y, int Z)>();
        foreach (var ((_, _, line, x, y, z), count) in counts)
        {
            if (count != 1 || !seen.Add((line, x, y, z))) continue;
            var key = line == 0 ? (line, y, z) : line == 1 ? (line, x, z) : (line, x, y);
            if (!lines.TryGetValue(key, out List<int>? starts)) lines[key] = starts = new List<int>();
            starts.Add(line == 0 ? x : line == 1 ? y : z);
        }

        var edges = new List<PreviewEdge>(lines.Count);
        foreach (var ((line, u, v), starts) in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            starts.Sort();
            for (int i = 0; i < starts.Count;)
            {
                int from = starts[i], to = from + 1;
                for (i++; i < starts.Count && starts[i] == to; i++) to++;
                float a = from * size, b = to * size, p = u * size, q = v * size;
                edges.Add(line == 0 ? new PreviewEdge(a, p, q, b, p, q, color, scale)
                    : line == 1 ? new PreviewEdge(p, a, q, p, b, q, color, scale)
                    : new PreviewEdge(p, q, a, p, q, b, color, scale));
            }
        }
        return edges;

        void Count(int axis, int plane, int line, Cell start)
        {
            var key = (axis, plane, line, start.X, start.Y, start.Z);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
    }

    private static Cell Step(Cell cell, int axis, int by) => axis == 0 ? cell with { X = cell.X + by }
        : axis == 1 ? cell with { Y = cell.Y + by } : cell with { Z = cell.Z + by };

    /// <summary>The twelve edges of a box.</summary>
    public static PreviewEdge[] Box(float x0, float y0, float z0, float x1, float y1, float z1,
        PreviewColor color, bool capped = true)
    {
        var edges = new PreviewEdge[12];
        int n = 0;
        foreach (float y in (ReadOnlySpan<float>)[y0, y1])
        foreach (float z in (ReadOnlySpan<float>)[z0, z1])
            edges[n++] = new PreviewEdge(x0, y, z, x1, y, z, color, 1f, capped);
        foreach (float x in (ReadOnlySpan<float>)[x0, x1])
        foreach (float z in (ReadOnlySpan<float>)[z0, z1])
            edges[n++] = new PreviewEdge(x, y0, z, x, y1, z, color, 1f, capped);
        foreach (float x in (ReadOnlySpan<float>)[x0, x1])
        foreach (float y in (ReadOnlySpan<float>)[y0, y1])
            edges[n++] = new PreviewEdge(x, y, z0, x, y, z1, color, 1f, capped);
        return edges;
    }

    /// <summary>
    /// When one face of a block fills the screen, its own outline is out of sight: a frame on
    /// that face around the aim point shows the target. Empty when the face's border is in view.
    /// <paramref name="halfWidth"/> and <paramref name="halfHeight"/> are tan of half the view angles.
    /// </summary>
    public static PreviewEdge[] CloseFaceFrame(in PreviewView view, double halfWidth, double halfHeight,
        Cell cell, int axis, int sign, double hitX, double hitY, double hitZ, PreviewColor color)
    {
        if (view.Parallel) return [];
        double fx = view.ForwardX, fy = view.ForwardY, fz = view.ForwardZ;
        double rx = -fz, rz = fx;
        double right = Math.Sqrt(rx * rx + rz * rz);
        if (right < 1e-6) { rx = 1; rz = 0; right = 1; }
        rx /= right;
        rz /= right;
        double ux = -rz * fy, uy = rz * fx - rx * fz, uz = rx * fy;
        Span<double> eye = [view.EyeX, view.EyeY, view.EyeZ];
        Span<double> low = [cell.X, cell.Y, cell.Z];
        double plane = low[axis] + (sign > 0 ? 1 : 0);
        int u = (axis + 1) % 3, v = (axis + 2) % 3;

        // All four directions near the screen corners end on this face?
        const double Inner = 0.85;
        foreach (int i in (ReadOnlySpan<int>)[-1, 1])
        foreach (int j in (ReadOnlySpan<int>)[-1, 1])
        {
            double a = i * halfWidth * Inner, b = j * halfHeight * Inner;
            Span<double> ray = [fx + rx * a + ux * b, fy + uy * b, fz + rz * a + uz * b];
            if (Math.Abs(ray[axis]) < 1e-9) return [];
            double t = (plane - eye[axis]) / ray[axis];
            if (t <= 0) return [];
            double pu = eye[u] + ray[u] * t, pv = eye[v] + ray[v] * t;
            if (pu < low[u] || pu > low[u] + 1 || pv < low[v] || pv > low[v] + 1) return [];
        }

        Span<double> hit = [hitX, hitY, hitZ];
        double distance = Math.Abs(plane - eye[axis]);
        double half = Math.Clamp(distance * halfHeight * 0.6, 0.06, 0.45);
        double cu = Math.Clamp(hit[u], low[u] + half, low[u] + 1 - half);
        double cv = Math.Clamp(hit[v], low[v] + half, low[v] + 1 - half);
        double level = plane + sign * 0.003;
        var frame = new PreviewEdge[4];
        ReadOnlySpan<(int U, int V)> corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)];
        for (int i = 0; i < 4; i++)
        {
            Span<float> a = [0, 0, 0], b = [0, 0, 0];
            a[axis] = b[axis] = (float)level;
            a[u] = (float)(cu + corners[i].U * half);
            a[v] = (float)(cv + corners[i].V * half);
            b[u] = (float)(cu + corners[(i + 1) & 3].U * half);
            b[v] = (float)(cv + corners[(i + 1) & 3].V * half);
            frame[i] = new PreviewEdge(a[0], a[1], a[2], b[0], b[1], b[2], color);
        }
        return frame;
    }
}
