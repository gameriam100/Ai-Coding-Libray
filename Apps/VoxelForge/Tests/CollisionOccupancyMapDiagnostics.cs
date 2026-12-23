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

        // Ray picking uses a conservative segment AABB to skip empty portions
        // of otherwise populated chunks. Verify both positive and negative cases.
        map.SetOccupied(new Cell(2, 7, 3));
        if (!map.IntersectsOccupiedBox(new Cell(2, 0, 3), new Cell(2, 15, 3)))
            throw new InvalidOperationException("Collision occupancy missed a populated vertical ray segment.");
        if (map.IntersectsOccupiedBox(new Cell(4, 0, 3), new Cell(4, 15, 3)))
            throw new InvalidOperationException("Collision occupancy reported an empty ray segment as occupied.");
        if (!map.IntersectsOccupiedBox(new Cell(0, 0, 0), new Cell(15, 15, 15)))
            throw new InvalidOperationException("Collision occupancy missed a populated full-chunk query.");
        map.SetOccupied(new Cell(18, 7, 3));
        if (!map.IntersectsOccupiedBox(new Cell(0, 0, 0), new Cell(31, 15, 15)))
            throw new InvalidOperationException("Collision occupancy missed a query spanning adjacent packed chunks.");
        if (map.IntersectsOccupiedBox(new Cell(16, 0, 4), new Cell(31, 15, 4)))
            throw new InvalidOperationException("Collision occupancy reported an empty adjacent chunk range as occupied.");
        if (!map.IntersectsOccupiedBox(new Cell(-32, 0, -16), new Cell(31, 15, 15)))
            throw new InvalidOperationException("Collision occupancy missed a large sparse multi-chunk query.");
        if (!map.IntersectsOccupiedBox(new Cell(0, 0, 0), new Cell(255, 255, 255)))
            throw new InvalidOperationException("Collision occupancy missed a full microvoxel-chunk query.");
        if (map.IntersectsOccupiedBox(new Cell(32, 0, 0), new Cell(255, 255, 255)))
            throw new InvalidOperationException("Collision occupancy reported an empty microvoxel-chunk range as occupied.");
    }
}
