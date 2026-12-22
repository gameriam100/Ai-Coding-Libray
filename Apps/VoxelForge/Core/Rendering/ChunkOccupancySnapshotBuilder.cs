namespace VoxelForge.Native;

internal readonly record struct ChunkOccupancyColumnSnapshot(
    int LocalX,
    int LocalZ,
    bool FallbackOccupied,
    RleSurfaceTransition[] Transitions);

/// <summary>
/// Expands immutable RLE column-transition snapshots into a chunk's 18-cubed
/// occupancy halo. The caller captures transitions from live world storage;
/// this CPU-heavy expansion can then run on a mesh worker without touching it.
/// </summary>
internal static class ChunkOccupancySnapshotBuilder
{
    private const int HaloSize = 18;

    public static byte[] Build(
        int originY,
        int minY,
        int maxY,
        IReadOnlyList<ChunkOccupancyColumnSnapshot> columns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var occupancy = new byte[HaloSize * HaloSize * HaloSize];
        for (int columnIndex = 0; columnIndex < columns.Count; columnIndex++)
        {
            if ((columnIndex & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
            ChunkOccupancyColumnSnapshot column = columns[columnIndex];
            if ((uint)column.LocalX >= HaloSize || (uint)column.LocalZ >= HaloSize)
                throw new ArgumentOutOfRangeException(nameof(columns), "Column coordinates must fit the chunk halo.");

            int columnOffset = column.LocalX + HaloSize * HaloSize * column.LocalZ;
            if (column.Transitions.Length == 0)
            {
                if (!column.FallbackOccupied) continue;
                for (int y = minY; y <= maxY; y++)
                {
                    int localY = y - originY + 1;
                    if ((uint)localY < HaloSize)
                        occupancy[columnOffset + HaloSize * localY] = 1;
                }
                continue;
            }

            int currentY = minY;
            bool occupied = column.Transitions[0].BelowType != 0;
            foreach (RleSurfaceTransition transition in column.Transitions)
            {
                int endY = Math.Clamp(transition.Y, minY, maxY + 1);
                if (occupied)
                {
                    for (int y = currentY; y < endY; y++)
                    {
                        int localY = y - originY + 1;
                        if ((uint)localY < HaloSize)
                            occupancy[columnOffset + HaloSize * localY] = 1;
                    }
                }
                currentY = endY;
                occupied = transition.AboveType != 0;
            }

            if (occupied)
            {
                for (int y = currentY; y <= maxY; y++)
                {
                    int localY = y - originY + 1;
                    if ((uint)localY < HaloSize)
                        occupancy[columnOffset + HaloSize * localY] = 1;
                }
            }
        }

        return occupancy;
    }
}
