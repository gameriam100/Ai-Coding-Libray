namespace VoxelForge.Native;

internal readonly record struct RleVoxelRun(ushort VoxelType, ushort RunLength);

internal readonly record struct RleStoredVoxel(int X, int Y, int Z, ushort VoxelType);

internal sealed class RleVoxelStorage
{
    public const int ColumnWidth = 32;
    public const int ColumnHeight = 256;
    public const int ColumnDepth = 32;

    private readonly Dictionary<RleChunkKey, RleChunkColumn> _columns = new();
    private long _storedVoxelCount;

    public long StoredVoxelCount => _storedVoxelCount;
    public int AllocatedChunkColumnCount => _columns.Count;

    public long StoredRunCount
    {
        get
        {
            long count = 0;
            foreach (RleChunkColumn column in _columns.Values)
                count += column.StoredRunCount;
            return count;
        }
    }

    public ushort GetVoxelType(int x, int y, int z)
    {
        if (y < 0) return 0;

        RleChunkKey key = GetKey(x, y, z);
        if (!_columns.TryGetValue(key, out RleChunkColumn? column))
            return 0;

        return column.GetVoxelType(FloorMod(x, ColumnWidth), y % ColumnHeight, FloorMod(z, ColumnDepth));
    }

    public bool SetVoxelType(int x, int y, int z, ushort voxelType)
    {
        if (y < 0) return false;

        RleChunkKey key = GetKey(x, y, z);
        int localX = FloorMod(x, ColumnWidth);
        int localY = y % ColumnHeight;
        int localZ = FloorMod(z, ColumnDepth);

        if (!_columns.TryGetValue(key, out RleChunkColumn? column))
        {
            if (voxelType == 0) return false;
            column = new RleChunkColumn();
            _columns.Add(key, column);
        }

        ushort previousType = column.GetVoxelType(localX, localY, localZ);
        if (!column.SetVoxelType(localX, localY, localZ, voxelType))
            return false;

        if (previousType == 0 && voxelType != 0)
            _storedVoxelCount++;
        else if (previousType != 0 && voxelType == 0)
            _storedVoxelCount--;

        if (column.IsEmpty)
            _columns.Remove(key);

        return true;
    }

    public IEnumerable<RleStoredVoxel> EnumerateVoxels()
    {
        foreach (KeyValuePair<RleChunkKey, RleChunkColumn> entry in _columns)
        {
            int originX = entry.Key.X * ColumnWidth;
            int originY = entry.Key.Section * ColumnHeight;
            int originZ = entry.Key.Z * ColumnDepth;

            foreach (RleStoredVoxel voxel in entry.Value.EnumerateVoxels(originX, originY, originZ))
                yield return voxel;
        }
    }

    public void Clear()
    {
        _columns.Clear();
        _storedVoxelCount = 0;
    }

    public bool Validate(out string error)
    {
        foreach (KeyValuePair<RleChunkKey, RleChunkColumn> entry in _columns)
        {
            if (entry.Value.IsEmpty)
            {
                error = "An empty chunk column is still allocated.";
                return false;
            }

            if (!entry.Value.Validate())
            {
                error = $"Invalid RLE data in chunk column ({entry.Key.X}, {entry.Key.Section}, {entry.Key.Z}).";
                return false;
            }
        }

        long countedVoxels = 0;
        foreach (RleChunkColumn column in _columns.Values)
            countedVoxels += column.NonAirVoxelCount;

        if (countedVoxels != _storedVoxelCount)
        {
            error = "The stored voxel count does not match the chunk data.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static RleChunkKey GetKey(int x, int y, int z) => new(
        FloorDiv(x, ColumnWidth),
        y / ColumnHeight,
        FloorDiv(z, ColumnDepth));

    private static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        return remainder < 0 ? quotient - 1 : quotient;
    }

    private static int FloorMod(int value, int divisor)
    {
        int remainder = value % divisor;
        return remainder < 0 ? remainder + divisor : remainder;
    }

    private readonly record struct RleChunkKey(int X, int Section, int Z);
}

internal sealed class RleChunkColumn
{
    private const int ColumnCount = RleVoxelStorage.ColumnWidth * RleVoxelStorage.ColumnDepth;
    private readonly List<RleVoxelRun>?[] _runs = new List<RleVoxelRun>?[ColumnCount];

    public long NonAirVoxelCount { get; private set; }
    public bool IsEmpty => NonAirVoxelCount == 0;

    public long StoredRunCount
    {
        get
        {
            long count = 0;
            foreach (List<RleVoxelRun>? runs in _runs)
                if (runs is not null)
                    count += runs.Count;
            return count;
        }
    }

    public ushort GetVoxelType(int x, int y, int z)
    {
        List<RleVoxelRun>? runs = _runs[GetColumnIndex(x, z)];
        if (runs is null) return 0;

        int runEnd = 0;
        foreach (RleVoxelRun run in runs)
        {
            runEnd += run.RunLength;
            if (y < runEnd) return run.VoxelType;
        }

        return 0;
    }

    public bool SetVoxelType(int x, int y, int z, ushort voxelType)
    {
        int columnIndex = GetColumnIndex(x, z);
        List<RleVoxelRun>? runs = _runs[columnIndex];
        ushort previousType = runs is null ? (ushort)0 : GetVoxelType(x, y, z);
        if (previousType == voxelType) return false;

        if (runs is null)
        {
            runs = [new RleVoxelRun(0, RleVoxelStorage.ColumnHeight)];
            _runs[columnIndex] = runs;
        }

        int runStart = 0;
        int runIndex = 0;
        for (; runIndex < runs.Count; runIndex++)
        {
            int runEnd = runStart + runs[runIndex].RunLength;
            if (y < runEnd) break;
            runStart = runEnd;
        }

        if (runIndex >= runs.Count) return false;

        RleVoxelRun oldRun = runs[runIndex];
        int beforeLength = y - runStart;
        int afterLength = oldRun.RunLength - beforeLength - 1;

        if (beforeLength > 0)
        {
            runs[runIndex] = new RleVoxelRun(oldRun.VoxelType, (ushort)beforeLength);
            runs.Insert(runIndex + 1, new RleVoxelRun(voxelType, 1));
            if (afterLength > 0)
                runs.Insert(runIndex + 2, new RleVoxelRun(oldRun.VoxelType, (ushort)afterLength));
            runIndex++;
        }
        else
        {
            runs[runIndex] = new RleVoxelRun(voxelType, 1);
            if (afterLength > 0)
                runs.Insert(runIndex + 1, new RleVoxelRun(oldRun.VoxelType, (ushort)afterLength));
        }

        MergeAdjacentRuns(runs, runIndex);

        if (previousType == 0 && voxelType != 0)
            NonAirVoxelCount++;
        else if (previousType != 0 && voxelType == 0)
            NonAirVoxelCount--;

        if (runs.Count == 1 && runs[0].VoxelType == 0 && runs[0].RunLength == RleVoxelStorage.ColumnHeight)
            _runs[columnIndex] = null;

        return true;
    }

    public IEnumerable<RleStoredVoxel> EnumerateVoxels(int originX, int originY, int originZ)
    {
        for (int columnIndex = 0; columnIndex < _runs.Length; columnIndex++)
        {
            List<RleVoxelRun>? runs = _runs[columnIndex];
            if (runs is null) continue;

            int localX = columnIndex % RleVoxelStorage.ColumnWidth;
            int localZ = columnIndex / RleVoxelStorage.ColumnWidth;
            int localY = 0;

            foreach (RleVoxelRun run in runs)
            {
                if (run.VoxelType != 0)
                {
                    for (int offset = 0; offset < run.RunLength; offset++)
                        yield return new RleStoredVoxel(
                            originX + localX,
                            originY + localY + offset,
                            originZ + localZ,
                            run.VoxelType);
                }

                localY += run.RunLength;
            }
        }
    }

    public bool Validate()
    {
        long countedVoxels = 0;

        foreach (List<RleVoxelRun>? runs in _runs)
        {
            if (runs is null) continue;
            if (runs.Count == 0) return false;

            int totalLength = 0;
            ushort previousType = 0;
            bool hasPreviousType = false;

            foreach (RleVoxelRun run in runs)
            {
                if (run.RunLength == 0 || (hasPreviousType && run.VoxelType == previousType))
                    return false;

                totalLength += run.RunLength;
                if (run.VoxelType != 0)
                    countedVoxels += run.RunLength;

                previousType = run.VoxelType;
                hasPreviousType = true;
            }

            if (totalLength != RleVoxelStorage.ColumnHeight)
                return false;

            if (runs.Count == 1 && runs[0].VoxelType == 0)
                return false;
        }

        return countedVoxels == NonAirVoxelCount;
    }

    private static int GetColumnIndex(int x, int z) => z * RleVoxelStorage.ColumnWidth + x;

    private static void MergeAdjacentRuns(List<RleVoxelRun> runs, int index)
    {
        if (index > 0 && runs[index - 1].VoxelType == runs[index].VoxelType)
        {
            RleVoxelRun previous = runs[index - 1];
            RleVoxelRun current = runs[index];
            runs[index - 1] = new RleVoxelRun(previous.VoxelType, (ushort)(previous.RunLength + current.RunLength));
            runs.RemoveAt(index);
            index--;
        }

        if (index + 1 < runs.Count && runs[index + 1].VoxelType == runs[index].VoxelType)
        {
            RleVoxelRun current = runs[index];
            RleVoxelRun next = runs[index + 1];
            runs[index] = new RleVoxelRun(current.VoxelType, (ushort)(current.RunLength + next.RunLength));
            runs.RemoveAt(index + 1);
        }
    }
}
