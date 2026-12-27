namespace VoxelForge.Native;

internal static class ChunkOccupancySnapshotDiagnostics
{
    public static void RunAll()
    {
        const int originY = 16;
        const int minY = 15;
        const int maxY = 31;
        var columns = new[]
        {
            new ChunkOccupancyColumnSnapshot(1, 2, false,
            [
                new RleSurfaceTransition(17, 0, 4),
                new RleSurfaceTransition(20, 4, 0),
                new RleSurfaceTransition(24, 0, 7),
                new RleSurfaceTransition(26, 7, 0)
            ]),
            new ChunkOccupancyColumnSnapshot(3, 4, true, Array.Empty<RleSurfaceTransition>()),
            new ChunkOccupancyColumnSnapshot(5, 6, false, Array.Empty<RleSurfaceTransition>()),
            new ChunkOccupancyColumnSnapshot(7, 8, false,
            [
                new RleSurfaceTransition(17, 5, 0)
            ])
        };

        byte[] occupancy = ChunkOccupancySnapshotBuilder.Build(originY, minY, maxY, columns);
        bool Occupied(int x, int y, int z) => occupancy[x + 18 * (y + 18 * z)] != 0;

        if (!Occupied(1, 2, 2) || !Occupied(1, 3, 2) || !Occupied(1, 4, 2) ||
            Occupied(1, 1, 2) || Occupied(1, 5, 2) ||
            Occupied(1, 8, 2) || !Occupied(1, 9, 2) || !Occupied(1, 10, 2) || Occupied(1, 11, 2))
            throw new InvalidOperationException("RLE transition ranges were not expanded correctly into the chunk halo.");

        if (!Occupied(3, 0, 4) || !Occupied(3, 16, 4) || Occupied(3, 17, 4) ||
            Occupied(5, 0, 6) || Occupied(5, 16, 6) ||
            !Occupied(7, 0, 8) || !Occupied(7, 1, 8) || Occupied(7, 2, 8))
            throw new InvalidOperationException("Empty-transition fallback or initially occupied columns were not handled correctly.");

        // Partial shapes (type 4) must not wall off light; full types stay solid.
        var opened = Array.ConvertAll(columns, c => ChunkOccupancySnapshotBuilder.OpenPartial(c, 4, type => type == 4));
        byte[] lit = ChunkOccupancySnapshotBuilder.Build(originY, minY, maxY, opened);
        if (lit[1 + 18 * (2 + 18 * 2)] != 0 || lit[1 + 18 * (9 + 18 * 2)] == 0 || lit[3 + 18 * (0 + 18 * 4)] != 0)
            throw new InvalidOperationException("Partial shapes were not opened for lighting.");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            ChunkOccupancySnapshotBuilder.Build(originY, minY, maxY, columns, cancelled.Token);
            throw new InvalidOperationException("Cancelled occupancy snapshot work did not observe cancellation.");
        }
        catch (OperationCanceledException) { }
    }
}
