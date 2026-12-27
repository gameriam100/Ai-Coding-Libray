namespace VoxelForge.Native;

internal readonly record struct ChunkOccupancyColumnSnapshot(
    int LocalX,
    int LocalZ,
    bool FallbackOccupied,
    RleSurfaceTransition[] Transitions);

/// <summary>
/// Expands immutable RLE column-transition snapshots into a chunk's 18-cubed
/// occupancy halo (or a larger cube when light needs padding). The caller captures transitions from live world storage;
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
        CancellationToken cancellationToken = default,
        int size = HaloSize)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var occupancy = new byte[size * size * size];
        for (int columnIndex = 0; columnIndex < columns.Count; columnIndex++)
        {
            if ((columnIndex & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
            ChunkOccupancyColumnSnapshot column = columns[columnIndex];
            if ((uint)column.LocalX >= size || (uint)column.LocalZ >= size)
                throw new ArgumentOutOfRangeException(nameof(columns), "Column coordinates must fit the chunk halo.");

            int columnOffset = column.LocalX + size * size * column.LocalZ;
            if (column.Transitions.Length == 0)
            {
                if (!column.FallbackOccupied) continue;
                for (int y = minY; y <= maxY; y++)
                {
                    int localY = y - originY + 1;
                    if ((uint)localY < size)
                        occupancy[columnOffset + size * localY] = 1;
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
                        if ((uint)localY < size)
                            occupancy[columnOffset + size * localY] = 1;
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
                    if ((uint)localY < size)
                        occupancy[columnOffset + size * localY] = 1;
                }
            }
        }

        return occupancy;
    }

    /// <summary>
    /// The column as light sees it: cells of partial shapes are open, inside the halo and
    /// beyond it. <paramref name="fallbackType"/> is the type of a column without transitions.
    /// </summary>
    public static ChunkOccupancyColumnSnapshot OpenPartial(ChunkOccupancyColumnSnapshot column,
        ushort fallbackType, Func<ushort, bool> isPartial)
    {
        ushort Open(ushort type) => type != 0 && isPartial(type) ? (ushort)0 : type;
        return column with
        {
            FallbackOccupied = column.FallbackOccupied && Open(fallbackType) != 0,
            Transitions = Array.ConvertAll(column.Transitions,
                t => new RleSurfaceTransition(t.Y, Open(t.BelowType), Open(t.AboveType)))
        };
    }

    /// <summary>True when a column has an empty cell below its highest block inside [minY, maxY].</summary>
    public static bool HasAirBelow(IReadOnlyList<RleSurfaceTransition> transitions, bool fallbackOccupied,
        int minY, int maxY, int surfaceHeight)
    {
        int top = Math.Min(maxY + 1, surfaceHeight);
        if (top <= minY) return false;
        if (transitions.Count == 0) return !fallbackOccupied;
        int currentY = minY;
        bool occupied = transitions[0].BelowType != 0;
        foreach (RleSurfaceTransition transition in transitions)
        {
            int endY = Math.Clamp(transition.Y, minY, maxY + 1);
            if (!occupied && currentY < Math.Min(endY, top)) return true;
            currentY = endY;
            occupied = transition.AboveType != 0;
        }
        return !occupied && currentY < top;
    }
}
