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
    }
}
