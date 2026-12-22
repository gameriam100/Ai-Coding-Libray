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

        var boxMap = new CollisionOccupancyMap();
        boxMap.SetOccupied(new Cell(-3, 7, -5));
        boxMap.SetOccupied(new Cell(-1, 8, -1));
        if (!boxMap.IntersectsOccupiedBox(new Cell(-4, 7, -6), new Cell(-1, 8, -1)) ||
            boxMap.IntersectsOccupiedBox(new Cell(-8, 7, -8), new Cell(-4, 8, -4)))
            throw new InvalidOperationException("Collision occupancy AABB query returned an incorrect overlap result.");

        var packed = new ulong[64];
        int crossingIndex = (4 * 16 + 3) * 16 + 14;
        packed[crossingIndex >> 6] |= 1UL << (crossingIndex & 63);
        if (!CollisionOccupancyMap.IntersectsPackedBox(packed, 12, 4, 3, 15, 4, 3) ||
            CollisionOccupancyMap.IntersectsPackedBox(packed, 0, 4, 3, 11, 4, 3))
            throw new InvalidOperationException("Packed collision AABB query mishandled a word-boundary crossing.");

        map.Clear();
        foreach (Cell cell in cells)
        {
            if (map.IsOccupied(cell))
                throw new InvalidOperationException("Collision occupancy Clear left stale cells.");
        }
    }
}
