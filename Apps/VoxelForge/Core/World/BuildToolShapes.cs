using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>One block change; an empty id removes the block.</summary>
internal readonly record struct CellEdit(Cell Cell, string Id);

/// <summary>
/// Pure geometry for the building tools. World reads go through get, which returns
/// "" (or null) for air. Boxes are inclusive and accept corners in any order.
/// Nothing here mutates the world: apply the returned cells or edits as one batch.
/// </summary>
internal static class BuildToolShapes
{
    public const int MaxCells = 6_000_000;
    public const int MaxThickness = 32;

    private static readonly (int X, int Y, int Z)[] Faces =
        [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    /// <summary>3D line; thickness is the brush diameter in blocks.</summary>
    public static HashSet<Cell> Line(Cell from, Cell to, int thickness = 1, CancellationToken token = default)
    {
        var path = new List<Cell>();
        Trace(from, to, path);
        return Brush(path, thickness, token);
    }

    /// <summary>Catmull-Rom curve passing through every control point.</summary>
    public static HashSet<Cell> Curve(IReadOnlyList<Cell> points, int thickness = 1, CancellationToken token = default)
    {
        if (points.Count == 0) return [];
        var path = new List<Cell> { points[0] };
        for (int i = 0; i + 1 < points.Count; i++)
        {
            Cell p0 = points[Math.Max(0, i - 1)], p1 = points[i], p2 = points[i + 1], p3 = points[Math.Min(points.Count - 1, i + 2)];
            int steps = Math.Max(1, 2 * Steps(p1, p2));
            if (steps > MaxCells) throw new ArgumentException("The curve is too long.");
            for (int step = 1; step <= steps; step++)
            {
                double t = (double)step / steps;
                var next = new Cell(
                    Spline(p0.X, p1.X, p2.X, p3.X, t), Spline(p0.Y, p1.Y, p2.Y, p3.Y, t), Spline(p0.Z, p1.Z, p2.Z, p3.Z, t));
                if (next != path[^1]) Trace(path[^1], next, path);
            }
        }
        return Brush(path, thickness, token);
    }

    /// <summary>
    /// Face-connected cells sharing the start cell's id (air included), limited to the
    /// box and to limit cells; truncated reports that more matched.
    /// </summary>
    public static List<Cell> FloodFill(Cell start, Func<Cell, string?> get, Cell a, Cell b, int limit, out bool truncated)
    {
        (Cell min, Cell max) = Order(a, b);
        truncated = false;
        var found = new List<Cell>();
        limit = Math.Min(limit, MaxCells);
        if (!Inside(start, min, max) || limit <= 0) return found;
        string target = get(start) ?? "";
        var seen = new HashSet<Cell> { start };
        found.Add(start);
        for (int head = 0; head < found.Count; head++)
        {
            Cell cell = found[head];
            foreach ((int x, int y, int z) in Faces)
            {
                var next = new Cell(cell.X + x, cell.Y + y, cell.Z + z);
                if (!Inside(next, min, max) || !seen.Add(next) || !Same(get(next), target)) continue;
                if (found.Count >= limit) { truncated = true; return found; }
                found.Add(next);
            }
        }
        return found;
    }

    public static List<CellEdit> Replace(Cell a, Cell b, Func<Cell, string?> get, string from, string to)
    {
        var edits = new List<CellEdit>();
        if (Same(from, to)) return edits;
        foreach (Cell cell in Box(a, b))
            if (Same(get(cell), from)) edits.Add(new CellEdit(cell, to));
        return edits;
    }

    /// <summary>
    /// Lays depth layers on the topmost block of each column of the box. The layers may
    /// rise above the box and only fill air.
    /// </summary>
    public static List<CellEdit> Overlay(Cell a, Cell b, Func<Cell, string?> get, string material, int depth = 1)
    {
        (Cell min, Cell max) = Checked(a, b);
        var edits = new List<CellEdit>();
        for (int x = min.X; x <= max.X; x++)
        for (int z = min.Z; z <= max.Z; z++)
        for (int y = max.Y; y >= min.Y; y--)
        {
            if (IsAir(get(new Cell(x, y, z)))) continue;
            for (int layer = 1; layer <= Math.Min(depth, MaxThickness); layer++)
            {
                var cell = new Cell(x, y + layer, z);
                if (!IsAir(get(cell))) break;
                edits.Add(new CellEdit(cell, material));
            }
            break;
        }
        return edits;
    }

    /// <summary>3x3x3 majority filter. New blocks take the most common neighbouring id.</summary>
    public static List<CellEdit> Smooth(Cell a, Cell b, Func<Cell, string?> get, int iterations = 1)
    {
        (Cell min, Cell max) = Checked(a, b);
        var changed = new Dictionary<Cell, string>();
        string Read(Cell cell) => changed.TryGetValue(cell, out string? id) ? id : get(cell) ?? "";
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int pass = 0; pass < Math.Clamp(iterations, 0, 16); pass++)
        {
            var next = new List<CellEdit>();
            foreach (Cell cell in Box(min, max))
            {
                counts.Clear();
                int solid = 0;
                for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                for (int z = -1; z <= 1; z++)
                {
                    string id = Read(new Cell(cell.X + x, cell.Y + y, cell.Z + z));
                    if (id.Length == 0) continue;
                    solid++;
                    counts[id] = counts.GetValueOrDefault(id) + 1;
                }

                bool occupied = Read(cell).Length != 0;
                if (occupied == solid >= 14) continue;
                string best = "";
                int bestCount = 0;
                if (!occupied)
                    foreach ((string id, int count) in counts)
                        if (count > bestCount || (count == bestCount && string.CompareOrdinal(id, best) < 0))
                            (best, bestCount) = (id, count);
                next.Add(new CellEdit(cell, best));
            }
            if (next.Count == 0) break;
            foreach (CellEdit edit in next) changed[edit.Cell] = edit.Id;
        }

        var edits = new List<CellEdit>();
        foreach ((Cell cell, string id) in changed)
            if (!Same(get(cell), id)) edits.Add(new CellEdit(cell, id));
        return edits;
    }

    /// <summary>Per column, by depth from the highest block: one top, then underDepth under, then deep.</summary>
    public static List<CellEdit> Naturalize(
        Cell a, Cell b, Func<Cell, string?> get, string top, string under, string deep, int underDepth = 3)
    {
        (Cell min, Cell max) = Checked(a, b);
        var edits = new List<CellEdit>();
        for (int x = min.X; x <= max.X; x++)
        for (int z = min.Z; z <= max.Z; z++)
        {
            int depth = -1;
            for (int y = max.Y; y >= min.Y; y--)
            {
                var cell = new Cell(x, y, z);
                string? current = get(cell);
                if (depth < 0 && IsAir(current)) continue;
                depth++;
                if (IsAir(current)) continue;
                string id = depth == 0 ? top : depth <= underDepth ? under : deep;
                if (!Same(current, id)) edits.Add(new CellEdit(cell, id));
            }
        }
        return edits;
    }

    /// <summary>
    /// Assigns each cell a weighted random id. The choice depends only on cell and seed,
    /// so it is stable under any enumeration order. An empty id is a valid air share.
    /// </summary>
    public static List<CellEdit> Scatter(IEnumerable<Cell> cells, IReadOnlyList<(string Id, int Weight)> mix, int seed)
    {
        long total = 0;
        foreach ((_, int weight) in mix) total += Math.Max(0, weight);
        if (total == 0) throw new ArgumentException("The mix has no weight.");
        var edits = new List<CellEdit>();
        foreach (Cell cell in cells)
        {
            long pick = (long)(Hash(cell, seed) % (ulong)total);
            foreach ((string id, int weight) in mix)
            {
                pick -= Math.Max(0, weight);
                if (pick >= 0) continue;
                edits.Add(new CellEdit(cell, id));
                break;
            }
        }
        return edits;
    }

    /// <summary>
    /// Origin offsets of count further copies of a box of the given size, stepped along
    /// direction (components -1, 0 or 1), gap blocks apart.
    /// </summary>
    public static List<Cell> StackOffsets(int sizeX, int sizeY, int sizeZ, Cell direction, int count, int gap = 0)
    {
        var offsets = new List<Cell>();
        if (direction == default) return offsets;
        int stepX = Math.Sign(direction.X) * (sizeX + gap), stepY = Math.Sign(direction.Y) * (sizeY + gap),
            stepZ = Math.Sign(direction.Z) * (sizeZ + gap);
        for (int i = 1; i <= Math.Min(count, 4096); i++) offsets.Add(new Cell(stepX * i, stepY * i, stepZ * i));
        return offsets;
    }

    /// <summary>
    /// Removes buried blocks of whatever is in the box, keeping every block within
    /// thickness face steps of air. Cells outside the box count as they are in the world.
    /// </summary>
    public static List<CellEdit> Hollow(Cell a, Cell b, Func<Cell, string?> get, int thickness = 1)
    {
        thickness = Math.Clamp(thickness, 1, 8);
        var near = new List<(int X, int Y, int Z)>();
        for (int x = -thickness; x <= thickness; x++)
        for (int y = -thickness; y <= thickness; y++)
        for (int z = -thickness; z <= thickness; z++)
        {
            int distance = Math.Abs(x) + Math.Abs(y) + Math.Abs(z);
            if (distance > 0 && distance <= thickness) near.Add((x, y, z));
        }
        near.Sort((p, q) => (Math.Abs(p.X) + Math.Abs(p.Y) + Math.Abs(p.Z)).CompareTo(Math.Abs(q.X) + Math.Abs(q.Y) + Math.Abs(q.Z)));

        var edits = new List<CellEdit>();
        foreach (Cell cell in Box(a, b))
        {
            if (IsAir(get(cell))) continue;
            bool buried = true;
            foreach ((int x, int y, int z) in near)
                if (IsAir(get(new Cell(cell.X + x, cell.Y + y, cell.Z + z)))) { buried = false; break; }
            if (buried) edits.Add(new CellEdit(cell, ""));
        }
        return edits;
    }

    /// <summary>The four vertical sides of the box.</summary>
    public static IEnumerable<Cell> Walls(Cell a, Cell b)
    {
        (Cell min, Cell max) = Order(a, b);
        foreach (Cell c in Box(min, max))
            if (c.X == min.X || c.X == max.X || c.Z == min.Z || c.Z == max.Z) yield return c;
    }

    /// <summary>The twelve edges of the box.</summary>
    public static IEnumerable<Cell> Outline(Cell a, Cell b)
    {
        (Cell min, Cell max) = Order(a, b);
        foreach (Cell c in Box(min, max))
        {
            int sides = (c.X == min.X || c.X == max.X ? 1 : 0) + (c.Y == min.Y || c.Y == max.Y ? 1 : 0) +
                (c.Z == min.Z || c.Z == max.Z ? 1 : 0);
            if (sides >= 2) yield return c;
        }
    }

    private static IEnumerable<Cell> Box(Cell a, Cell b)
    {
        (Cell min, Cell max) = Checked(a, b);
        return Enumerate(min, max);

        static IEnumerable<Cell> Enumerate(Cell min, Cell max)
        {
            for (int x = min.X; x <= max.X; x++)
            for (int y = min.Y; y <= max.Y; y++)
            for (int z = min.Z; z <= max.Z; z++)
                yield return new Cell(x, y, z);
        }
    }

    private static (Cell Min, Cell Max) Order(Cell a, Cell b) =>
        (new Cell(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z)),
         new Cell(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z)));

    private static (Cell Min, Cell Max) Checked(Cell a, Cell b)
    {
        (Cell min, Cell max) = Order(a, b);
        long x = (long)max.X - min.X + 1, y = (long)max.Y - min.Y + 1, z = (long)max.Z - min.Z + 1;
        if (x > MaxCells || y > MaxCells || z > MaxCells || x * y > MaxCells || x * y * z > MaxCells)
            throw new ArgumentException($"The area is limited to {MaxCells:N0} cells.");
        return (min, max);
    }

    private static bool Inside(Cell c, Cell min, Cell max) =>
        c.X >= min.X && c.X <= max.X && c.Y >= min.Y && c.Y <= max.Y && c.Z >= min.Z && c.Z <= max.Z;

    private static bool IsAir(string? id) => string.IsNullOrEmpty(id);

    private static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    private static int Steps(Cell a, Cell b) =>
        Math.Max(Math.Abs(b.X - a.X), Math.Max(Math.Abs(b.Y - a.Y), Math.Abs(b.Z - a.Z)));

    // Appends the cells after from up to and including to (from too when the path is empty).
    private static void Trace(Cell from, Cell to, List<Cell> path)
    {
        int steps = Steps(from, to);
        if (steps > MaxCells - path.Count) throw new ArgumentException("The line is too long.");
        if (path.Count == 0) path.Add(from);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            path.Add(new Cell(Round(from.X + (to.X - from.X) * t), Round(from.Y + (to.Y - from.Y) * t), Round(from.Z + (to.Z - from.Z) * t)));
        }
    }

    private static int Round(double value) => (int)Math.Floor(value + 0.5);

    private static int Spline(int p0, int p1, int p2, int p3, double t) => Round(0.5 *
        (2.0 * p1 + ((double)p2 - p0) * t + (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t * t +
         (3.0 * p1 - p0 - 3.0 * p2 + p3) * t * t * t));

    private static HashSet<Cell> Brush(List<Cell> path, int thickness, CancellationToken token)
    {
        thickness = Math.Clamp(thickness, 1, MaxThickness);
        var offsets = new List<(int X, int Y, int Z)>();
        int low = -(thickness - 1) / 2, high = thickness / 2;
        double centre = (low + high) / 2.0, radius = thickness / 2.0;
        for (int x = low; x <= high; x++)
        for (int y = low; y <= high; y++)
        for (int z = low; z <= high; z++)
            if ((x - centre) * (x - centre) + (y - centre) * (y - centre) + (z - centre) * (z - centre) <= radius * radius)
                offsets.Add((x, y, z));

        var cells = new HashSet<Cell>();
        foreach (Cell point in path)
        {
            token.ThrowIfCancellationRequested();
            foreach ((int x, int y, int z) in offsets) cells.Add(new Cell(point.X + x, point.Y + y, point.Z + z));
            if (cells.Count > MaxCells) throw new ArgumentException("The stroke is too large.");
        }
        return cells;
    }

    private static ulong Hash(Cell cell, int seed)
    {
        unchecked
        {
            ulong h = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL;
            foreach (int part in (ReadOnlySpan<int>)[cell.X, cell.Y, cell.Z])
            {
                h = (h ^ (uint)part) * 0xBF58476D1CE4E5B9UL;
                h ^= h >> 31;
            }
            h *= 0x94D049BB133111EBUL;
            return h ^ (h >> 29);
        }
    }
}
