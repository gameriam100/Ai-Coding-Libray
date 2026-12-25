namespace VoxelForge.Native;

internal static class CollisionOccupancyMapDiagnostics
{
    public static void RunAll()
    {
        var map = new CollisionOccupancyMap();
        Cell[] cells =
        [
            new(-1, 0, -1),
            new(-16, 15, -16),
            new(-17, 16, -17),
            new(16, 31, 16),
            new(0, 299, 0)
        ];

        foreach (Cell cell in cells)
            map.SetOccupied(cell);

        foreach (Cell cell in cells)
        {
            if (!map.IsOccupied(cell))
                throw new InvalidOperationException(
                    $"Collision occupancy lost signed-coordinate cell {cell.X},{cell.Y},{cell.Z}.");
        }

        map.ClearOccupied(cells[0]);
        if (map.IsOccupied(cells[0]))
            throw new InvalidOperationException("Collision occupancy did not clear a negative-coordinate cell.");

        if (map.IsOccupied(new Cell(-1, -1, -1)))
            throw new InvalidOperationException("Collision occupancy reported a cell below the world as occupied.");

        map.Clear();
        foreach (Cell cell in cells)
        {
            if (map.IsOccupied(cell))
                throw new InvalidOperationException("Collision occupancy Clear left stale cells.");
        }

        // Ray picking queries conservative AABBs across allocated and empty pages.
        map.SetOccupied(new Cell(2, 7, 3));
        if (!map.IntersectsOccupiedBox(new Cell(2, 0, 3), new Cell(2, 15, 3)))
            throw new InvalidOperationException("Collision occupancy missed a populated vertical ray segment.");
        if (map.IntersectsOccupiedBox(new Cell(4, 0, 3), new Cell(4, 15, 3)))
            throw new InvalidOperationException("Collision occupancy reported an empty ray segment as occupied.");
        if (!map.IntersectsOccupiedBox(new Cell(0, 0, 0), new Cell(15, 15, 15)))
            throw new InvalidOperationException("Collision occupancy missed a populated full-chunk query.");
        map.SetOccupied(new Cell(18, 7, 3));
        if (!map.IntersectsOccupiedBox(new Cell(0, 0, 0), new Cell(31, 15, 15)))
            throw new InvalidOperationException("Collision occupancy missed a query spanning adjacent pages.");
        if (map.IntersectsOccupiedBox(new Cell(16, 0, 4), new Cell(31, 15, 4)))
            throw new InvalidOperationException("Collision occupancy reported an empty adjacent page as occupied.");
        if (!map.IntersectsOccupiedBox(new Cell(-32, 0, -16), new Cell(31, 15, 15)))
            throw new InvalidOperationException("Collision occupancy missed a sparse negative-to-positive query.");
        if (!map.IntersectsOccupiedBox(new Cell(0, 0, 0), new Cell(255, 255, 255)))
            throw new InvalidOperationException("Collision occupancy missed a full microvoxel-chunk query.");
        if (map.IntersectsOccupiedBox(new Cell(32, 0, 0), new Cell(255, 255, 255)))
            throw new InvalidOperationException("Collision occupancy reported an empty microvoxel region as occupied.");

        var spans = new CollisionOccupancyMap();
        spans.SetOccupiedVerticalSpan(-17, -1, 14, 21);
        for (int y = 14; y <= 34; y++)
            if (!spans.IsOccupied(new Cell(-17, y, -1)))
                throw new InvalidOperationException($"Bulk vertical occupancy missed cell (-17, {y}, -1).");

        spans.ClearOccupiedVerticalSpan(-17, -1, 18, 5);
        for (int y = 14; y <= 34; y++)
        {
            bool expected = y < 18 || y > 22;
            if (spans.IsOccupied(new Cell(-17, y, -1)) != expected)
                throw new InvalidOperationException($"Bulk vertical clear produced the wrong occupancy at (-17, {y}, -1).");
        }

        spans.SetOccupiedVerticalSpan(32, 15, 15, 3);
        if (!spans.IsOccupied(new Cell(32, 15, 15)) ||
            !spans.IsOccupied(new Cell(32, 16, 15)) ||
            !spans.IsOccupied(new Cell(32, 17, 15)))
            throw new InvalidOperationException("Bulk vertical occupancy failed across a chunk boundary.");
        spans.ClearOccupiedVerticalSpan(32, 15, 15, 3);
        if (spans.IsOccupied(new Cell(32, 15, 15)) ||
            spans.IsOccupied(new Cell(32, 16, 15)) ||
            spans.IsOccupied(new Cell(32, 17, 15)))
            throw new InvalidOperationException("Bulk vertical clear failed across a chunk boundary.");

        var box = new CollisionOccupancyMap();
        Cell[] boxCells =
        [
            new(-17, 0, -1),
            new(-16, 0, -16),
            new(-1, 7, -1),
            new(0, 0, 0),
            new(15, 15, 15),
            new(16, 16, 16),
            new(17, 16, 17),
            new(32, 16, 16)
        ];
        foreach (Cell cell in boxCells) box.SetOccupied(cell);
        box.ClearOccupiedBox(new Cell(-16, 0, -16), new Cell(17, 16, 17));
        if (box.IsOccupied(new Cell(-16, 0, -16)) ||
            box.IsOccupied(new Cell(-1, 7, -1)) ||
            box.IsOccupied(new Cell(0, 0, 0)) ||
            box.IsOccupied(new Cell(15, 15, 15)) ||
            box.IsOccupied(new Cell(16, 16, 16)) ||
            box.IsOccupied(new Cell(17, 16, 17)))
            throw new InvalidOperationException("Packed collision AABB clear left an occupied cell inside the requested bounds.");
        if (!box.IsOccupied(new Cell(-17, 0, -1)) ||
            !box.IsOccupied(new Cell(32, 16, 16)))
            throw new InvalidOperationException("Packed collision AABB clear modified cells outside the requested bounds.");
    }
}
