using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>A vertical run of one block id in one column; an empty id removes.</summary>
internal readonly record struct BlockRun(int X, int Z, int StartY, int Length, string Id);

/// <summary>Pure helpers that turn building actions into world edits.</summary>
internal static class EditPlanning
{
    /// <summary>
    /// Groups edits into vertical runs, the cheapest way to write the world. A later
    /// edit of the same cell replaces an earlier one.
    /// </summary>
    public static List<BlockRun> Runs(IEnumerable<CellEdit> edits)
    {
        var last = new Dictionary<Cell, string>();
        foreach (CellEdit edit in edits) last[edit.Cell] = edit.Id;
        var cells = new Cell[last.Count];
        last.Keys.CopyTo(cells, 0);
        Array.Sort(cells, static (a, b) =>
            a.X != b.X ? a.X.CompareTo(b.X) : a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.Y.CompareTo(b.Y));

        var runs = new List<BlockRun>();
        foreach (Cell cell in cells)
        {
            string id = last[cell];
            if (runs.Count > 0 && runs[^1] is var run && run.X == cell.X && run.Z == cell.Z &&
                run.StartY + run.Length == cell.Y && string.Equals(run.Id, id, StringComparison.Ordinal))
                runs[^1] = run with { Length = run.Length + 1 };
            else
                runs.Add(new BlockRun(cell.X, cell.Z, cell.Y, 1, id));
        }
        return runs;
    }

    /// <summary>The box as smaller boxes that leave out the given cells.</summary>
    public static List<(Cell Min, Cell Max)> Without(Cell min, Cell max, IEnumerable<Cell> cells)
    {
        List<(Cell Min, Cell Max)> boxes = [(min, max)];
        foreach (Cell cell in cells)
            for (int i = boxes.Count - 1; i >= 0; i--)
            {
                (Cell a, Cell b) = boxes[i];
                if (cell.X < a.X || cell.X > b.X || cell.Y < a.Y || cell.Y > b.Y || cell.Z < a.Z || cell.Z > b.Z) continue;
                boxes.RemoveAt(i);
                if (a.X < cell.X) boxes.Add((a, b with { X = cell.X - 1 }));
                if (b.X > cell.X) boxes.Add((a with { X = cell.X + 1 }, b));
                if (a.Y < cell.Y) boxes.Add((a with { X = cell.X }, new Cell(cell.X, cell.Y - 1, b.Z)));
                if (b.Y > cell.Y) boxes.Add((new Cell(cell.X, cell.Y + 1, a.Z), b with { X = cell.X }));
                if (a.Z < cell.Z) boxes.Add((new Cell(cell.X, cell.Y, a.Z), new Cell(cell.X, cell.Y, cell.Z - 1)));
                if (b.Z > cell.Z) boxes.Add((new Cell(cell.X, cell.Y, cell.Z + 1), new Cell(cell.X, cell.Y, b.Z)));
            }
        return boxes;
    }

    /// <summary>
    /// Minimum corner of a clip placed against a face: it grows away from that face and is
    /// centred on the target along the other horizontal axes, with its bottom on the target.
    /// </summary>
    public static Cell PlacementOrigin(Cell target, Cell normal, int sizeX, int sizeY, int sizeZ) => new(
        normal.X > 0 ? target.X : normal.X < 0 ? target.X - sizeX + 1 : target.X - (sizeX - 1) / 2,
        normal.Y < 0 ? target.Y - sizeY + 1 : target.Y,
        normal.Z > 0 ? target.Z : normal.Z < 0 ? target.Z - sizeZ + 1 : target.Z - (sizeZ - 1) / 2);

    /// <summary>The id of a block after turning it and then mirroring it vertically.</summary>
    public static string OrientId(string id, int quarterTurns, bool flipY)
    {
        if (!BlockOrientation.TryParse(id, out string baseId, out BlockOrientation orientation))
        {
            baseId = id;
            orientation = default;
        }
        orientation = orientation.Rotate(quarterTurns);
        if (flipY) orientation = orientation.Flip();
        return orientation.Compose(baseId);
    }

    /// <summary>Box fills that have no other home: Shell, Ceiling, Pillars and Checkerboard.</summary>
    public static IEnumerable<Cell> Pattern(Cell a, Cell b, string pattern)
    {
        var min = new Cell(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        var max = new Cell(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
        if ((double)(max.X - (long)min.X + 1) * (max.Y - (long)min.Y + 1) * (max.Z - (long)min.Z + 1) > BuildToolShapes.MaxCells)
            throw new ArgumentException($"The area is limited to {BuildToolShapes.MaxCells:N0} cells.");
        for (int x = min.X; x <= max.X; x++)
        for (int y = min.Y; y <= max.Y; y++)
        for (int z = min.Z; z <= max.Z; z++)
        {
            bool ex = x == min.X || x == max.X, ey = y == min.Y || y == max.Y, ez = z == min.Z || z == max.Z;
            bool write = pattern switch
            {
                "Shell" => ex || ey || ez,
                "Ceiling" => y == max.Y,
                "Pillars" => ex && ez,
                "Checkerboard" => ((x - min.X) + (y - min.Y) + (z - min.Z)) % 2 == 0,
                _ => throw new ArgumentException("Unknown pattern.", nameof(pattern))
            };
            if (write) yield return new Cell(x, y, z);
        }
    }
}
