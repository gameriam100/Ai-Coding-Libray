namespace VoxelForge.Native;

[RegressionSuite]
internal static class BuildToolShapesDiagnostics
{
    public static void RunAll()
    {
        LinesAndCurves();
        FillAndReplace();
        TerrainTools();
        BoxAndShapeTools();
    }

    private static Dictionary<Cell, string> Fill(Cell a, Cell b, string id)
    {
        var world = new Dictionary<Cell, string>();
        for (int x = a.X; x <= b.X; x++)
        for (int y = a.Y; y <= b.Y; y++)
        for (int z = a.Z; z <= b.Z; z++)
            world[new Cell(x, y, z)] = id;
        return world;
    }

    private static Func<Cell, string?> Read(Dictionary<Cell, string> world) => cell => world.GetValueOrDefault(cell);

    private static void LinesAndCurves()
    {
        var line = BuildToolShapes.Line(new Cell(0, 0, 0), new Cell(4, 2, -4));
        Equal(5, line.Count, "thin line length");
        Check(line.Contains(new Cell(2, 1, -2)) && line.Contains(new Cell(4, 2, -4)), "line cells");
        Equal(19, BuildToolShapes.Line(default, default, 3).Count, "thickness 3 is a ball without corners");
        Check(BuildToolShapes.Line(default, new Cell(5, 0, 0), 2).Count >= 12, "thickness 2 widens the line");

        Cell[] points = [new(0, 0, 0), new(10, 5, 0), new(10, 5, 10), new(0, 0, 10)];
        var curve = BuildToolShapes.Curve(points);
        Check(points.All(curve.Contains), "curve passes through its points");
        Check(curve.All(cell => cell == points[^1] || curve.Count(other => other != cell &&
            Math.Abs(other.X - cell.X) <= 1 && Math.Abs(other.Y - cell.Y) <= 1 && Math.Abs(other.Z - cell.Z) <= 1) >= 1), "curve is connected");
        Equal(1, BuildToolShapes.Curve([default]).Count, "one point curve");
    }

    private static void FillAndReplace()
    {
        var world = Fill(new Cell(0, 0, 0), new Cell(4, 0, 0), "stone");
        world[new Cell(2, 0, 0)] = "dirt";
        var found = BuildToolShapes.FloodFill(default, Read(world), default, new Cell(4, 0, 0), 100, out bool truncated);
        Equal(2, found.Count, "fill stops at another id");
        Check(!truncated, "not truncated");
        found = BuildToolShapes.FloodFill(new Cell(0, 1, 0), Read(world), default, new Cell(4, 2, 0), 4, out truncated);
        Check(found.Count == 4 && truncated && found.All(c => c.Y >= 1 && c.Y <= 2), "air fill is bounded and limited");

        var edits = BuildToolShapes.Replace(default, new Cell(4, 0, 0), Read(world), "STONE", "glass");
        Check(edits.Count == 4 && edits.All(e => e.Id == "glass" && e.Cell.X != 2), "replace one id");
        Equal(0, BuildToolShapes.Replace(default, new Cell(4, 0, 0), Read(world), "stone", "stone").Count, "replace with itself");
    }

    private static void TerrainTools()
    {
        var world = Fill(new Cell(0, 0, 0), new Cell(0, 5, 0), "stone");
        var overlay = BuildToolShapes.Overlay(default, new Cell(1, 5, 0), Read(world), "snow", 2);
        Check(overlay.SequenceEqual([new CellEdit(new Cell(0, 6, 0), "snow"), new CellEdit(new Cell(0, 7, 0), "snow")]), "overlay above the top");

        var natural = BuildToolShapes.Naturalize(default, new Cell(0, 8, 0), Read(world), "grass", "dirt", "stone", 2);
        Check(natural.SequenceEqual([
            new CellEdit(new Cell(0, 5, 0), "grass"), new CellEdit(new Cell(0, 4, 0), "dirt"), new CellEdit(new Cell(0, 3, 0), "dirt")]),
            "naturalize layers");

        var ground = Fill(new Cell(-6, -3, -6), new Cell(6, 0, 6), "stone");
        ground[new Cell(0, 1, 0)] = "stone"; // spike
        ground.Remove(new Cell(3, 0, 3));    // pit
        var smooth = BuildToolShapes.Smooth(new Cell(-4, -1, -4), new Cell(4, 2, 4), Read(ground));
        Check(smooth.Contains(new CellEdit(new Cell(0, 1, 0), "")), "spike removed");
        Check(smooth.Contains(new CellEdit(new Cell(3, 0, 3), "stone")), "pit filled");
        Equal(2, smooth.Count, "flat ground is stable");

        var cells = Fill(default, new Cell(19, 0, 19), "stone").Keys.ToList();
        (string, int)[] mix = [("a", 3), ("b", 1), ("never", 0)];
        var scattered = BuildToolShapes.Scatter(cells, mix, 7);
        cells.Reverse();
        var again = BuildToolShapes.Scatter(cells, mix, 7);
        Check(scattered.Count == 400 && scattered.ToHashSet().SetEquals(again), "scatter is order independent");
        int a = scattered.Count(e => e.Id == "a");
        Check(a is > 260 and < 340 && scattered.All(e => e.Id != "never"), "scatter follows weights");
        Check(!BuildToolShapes.Scatter(cells, mix, 8).ToHashSet().SetEquals(scattered), "seed changes the mix");
    }

    private static void BoxAndShapeTools()
    {
        var solid = Fill(new Cell(0, 0, 0), new Cell(4, 4, 4), "stone");
        var hollow = BuildToolShapes.Hollow(default, new Cell(4, 4, 4), Read(solid));
        Equal(27, hollow.Count, "shell of one");
        Check(hollow.All(e => e.Id == "" && e.Cell.X is > 0 and < 4), "only the interior is removed");
        Equal(1, BuildToolShapes.Hollow(default, new Cell(4, 4, 4), Read(solid), 2).Count, "shell of two");
        // A selection inside solid rock has no air nearby, so all of it is buried.
        Equal(27, BuildToolShapes.Hollow(new Cell(1, 1, 1), new Cell(3, 3, 3), Read(solid)).Count, "outside blocks count");

        Equal(48, BuildToolShapes.Walls(new Cell(4, 2, 4), default).Count(), "walls");
        Equal(44, BuildToolShapes.Outline(default, new Cell(4, 4, 4)).Count(), "outline edges");
        Check(BuildToolShapes.StackOffsets(3, 2, 4, new Cell(0, 0, -1), 2, 1)
            .SequenceEqual([new Cell(0, 0, -5), new Cell(0, 0, -10)]), "stack offsets");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }

    private static void Equal<T>(T expected, T actual, string scenario) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{scenario}: expected {expected}, got {actual}.");
}
