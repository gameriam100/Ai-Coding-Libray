namespace VoxelForge.Native;

internal readonly record struct RleVoxelRun(ushort VoxelType, ushort RunLength);

internal readonly record struct RleStoredVoxel(int X, int Y, int Z, ushort VoxelType);

internal readonly record struct RleVoxelAddress(int X, int Y, int Z);

internal readonly record struct RleVoxelSpan(int X, int Z, int StartY, int Length, ushort VoxelType);

internal readonly record struct RleVoxelColumnAddress(int X, int Z);

internal readonly record struct RleSurfaceTransition(int Y, ushort BelowType, ushort AboveType);

/// <summary>
/// The changes of many columns of one section, worked out off the UI thread: the new
/// column table to put in place, and the old values for undo.
/// </summary>
internal sealed record PreparedSection(
    Dictionary<int, RleVoxelRun[]> Before, Dictionary<int, RleVoxelRun[]> After,
    Dictionary<int, RleVoxelRun[]?> Reverse, long VoxelDelta);

internal sealed record RleChunkSnapshot(string Key, int X, int Section, int Z, long Version, RleVoxelSpan[] Spans);

internal sealed class RleVoxelStorage : IVoxelMaterialLookup<RleVoxelAddress>
{
    public const int ColumnWidth = 32;
    public const int ColumnHeight = 256;
    public const int ColumnDepth = 32;

    private readonly Dictionary<RleChunkKey, RleChunkColumn> _columns = new();
    private readonly SortedSet<int> _indexedChunkXs = new();
    private readonly Dictionary<int, SortedSet<int>> _indexedChunkZsByX = new();
    private readonly Dictionary<(int X, int Z), SortedSet<int>> _indexedSectionsByHorizontal = new();
    private readonly Dictionary<RleWorldColumnKey, RleColumnMetadata> _columnMetadata = new();
    private readonly VoxelRegionChangeTracker _regionChanges = new();
    private long _storedVoxelCount;
    // Raised for every swapped section: a cached height of it is then out of date.
    private readonly Dictionary<(int ChunkX, int ChunkZ), int> _heightStamps = new();

    /// <summary>Records the old runs of every column this storage changes (undo).</summary>
    public EditStep? Journal;

    public long StoredVoxelCount => _storedVoxelCount;

    /// <summary>Rough heap size of a clone, for bounding undo memory.</summary>
    public long EstimatedBytes =>
        _columns.Values.Sum(column => column.EstimatedBytes) + 96L * _columnMetadata.Count;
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

    public bool TryGetMaterial(RleVoxelAddress coordinate, out ushort materialId)
    {
        materialId = GetVoxelType(coordinate.X, coordinate.Y, coordinate.Z);
        return materialId != 0;
    }

    public bool IsOccupied(RleVoxelAddress coordinate) =>
        GetVoxelType(coordinate.X, coordinate.Y, coordinate.Z) != 0;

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
            AddChunkColumnIndex(key);
        }

        ushort previousType = column.GetVoxelType(localX, localY, localZ);
        int index = ColumnKey.IndexOf(localX, localZ);
        RleVoxelRun[]? old = column.GetRuns(index);
        if (!column.SetVoxelType(localX, localY, localZ, voxelType))
            return false;
        Journal?.RecordColumn(ToColumnKey(key), index, old);

        if (previousType == 0 && voxelType != 0)
            _storedVoxelCount++;
        else if (previousType != 0 && voxelType == 0)
            _storedVoxelCount--;

        if (column.IsEmpty)
        {
            _columns.Remove(key);
            RemoveChunkColumnIndex(key);
        }

        MarkChunkDirty(key);
        InvalidateHeightCache(x, z);
        return true;
    }

    public int SetVoxelTypes(IEnumerable<RleStoredVoxel> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);

        var grouped = new Dictionary<RleColumnKey, List<(int Y, ushort VoxelType)>>();
        foreach (RleStoredVoxel voxel in updates)
        {
            if (voxel.Y < 0) continue;

            RleChunkKey chunkKey = GetKey(voxel.X, voxel.Y, voxel.Z);
            var columnKey = new RleColumnKey(
                chunkKey,
                FloorMod(voxel.X, ColumnWidth),
                FloorMod(voxel.Z, ColumnDepth));

            if (!grouped.TryGetValue(columnKey, out List<(int Y, ushort VoxelType)>? columnUpdates))
                grouped[columnKey] = columnUpdates = new List<(int Y, ushort VoxelType)>();

            columnUpdates.Add((voxel.Y % ColumnHeight, voxel.VoxelType));
        }

        int changedCount = 0;
        foreach (KeyValuePair<RleColumnKey, List<(int Y, ushort VoxelType)>> entry in grouped)
        {
            RleColumnKey key = entry.Key;
            if (!_columns.TryGetValue(key.Chunk, out RleChunkColumn? column))
            {
                if (!entry.Value.Any(update => update.VoxelType != 0))
                    continue;

                column = new RleChunkColumn();
                _columns.Add(key.Chunk, column);
                AddChunkColumnIndex(key.Chunk);
            }

            int index = ColumnKey.IndexOf(key.LocalX, key.LocalZ);
            RleVoxelRun[]? old = column.GetRuns(index);
            int columnChanges = column.SetVoxelTypes(key.LocalX, key.LocalZ, entry.Value, out int occupancyDelta);
            if (columnChanges > 0) Journal?.RecordColumn(ToColumnKey(key.Chunk), index, old);
            changedCount += columnChanges;
            _storedVoxelCount += occupancyDelta;

            if (column.IsEmpty)
            {
                _columns.Remove(key.Chunk);
                RemoveChunkColumnIndex(key.Chunk);
            }
            if (columnChanges > 0)
            {
                MarkChunkDirty(key.Chunk);
                InvalidateHeightCache(key.Chunk.X * ColumnWidth + key.LocalX, key.Chunk.Z * ColumnDepth + key.LocalZ);
            }
        }

        return changedCount;
    }

    public int SetVoxelSpan(int x, int z, int startY, int length, ushort voxelType)
    {
        if (startY < 0 || length <= 0)
            return 0;

        int endY = checked(startY + length);
        int changedCount = 0;
        int y = startY;
        while (y < endY)
        {
            int section = y / ColumnHeight;
            int localY = y % ColumnHeight;
            int spanLength = Math.Min(endY - y, ColumnHeight - localY);
            RleChunkKey key = new(FloorDiv(x, ColumnWidth), section, FloorDiv(z, ColumnDepth));

            if (!_columns.TryGetValue(key, out RleChunkColumn? column))
            {
                if (voxelType == 0)
                {
                    y += spanLength;
                    continue;
                }

                column = new RleChunkColumn();
                _columns.Add(key, column);
                AddChunkColumnIndex(key);
            }

            int index = ColumnKey.IndexOf(x, z);
            RleVoxelRun[]? old = column.GetRuns(index);
            int sectionChanges = column.SetVoxelSpan(
                FloorMod(x, ColumnWidth),
                FloorMod(z, ColumnDepth),
                localY,
                spanLength,
                voxelType,
                out int occupancyDelta);
            if (sectionChanges > 0) Journal?.RecordColumn(ToColumnKey(key), index, old);
            changedCount += sectionChanges;
            _storedVoxelCount += occupancyDelta;

            if (column.IsEmpty)
            {
                _columns.Remove(key);
                RemoveChunkColumnIndex(key);
            }
            if (sectionChanges > 0)
                MarkChunkDirty(key);

            y += spanLength;
        }

        if (changedCount > 0)
            InvalidateHeightCache(x, z);

        return changedCount;
    }

    public int GetSurfaceHeight(int x, int z, int maxYExclusive)
    {
        if (maxYExclusive <= 0)
            return -1;

        RleWorldColumnKey key = new(x, z);
        RleColumnMetadata metadata = GetOrCreateMetadata(key);
        int stamp = _heightStamps.Count == 0 ? 0
            : _heightStamps.GetValueOrDefault((FloorDiv(x, ColumnWidth), FloorDiv(z, ColumnDepth)));
        if (metadata.HeightValid && metadata.HeightLimit == maxYExclusive && metadata.HeightStamp == stamp)
            return metadata.Height;

        int highest = -1;
        int section = (maxYExclusive - 1) / ColumnHeight;
        int localX = FloorMod(x, ColumnWidth);
        int localZ = FloorMod(z, ColumnDepth);
        int chunkX = FloorDiv(x, ColumnWidth);
        int chunkZ = FloorDiv(z, ColumnDepth);

        for (; section >= 0; section--)
        {
            if (!_columns.TryGetValue(new RleChunkKey(chunkX, section, chunkZ), out RleChunkColumn? column))
                continue;

            int sectionLimit = Math.Min(ColumnHeight, maxYExclusive - section * ColumnHeight);
            int localHeight = column.GetHighestOccupiedY(localX, localZ, sectionLimit);
            if (localHeight >= 0)
            {
                highest = section * ColumnHeight + localHeight;
                break;
            }
        }

        metadata.Height = highest;
        metadata.HeightLimit = maxYExclusive;
        metadata.HeightValid = true;
        metadata.HeightStamp = stamp;
        return highest;
    }

    public IReadOnlyList<RleSurfaceTransition> GetColumnTransitions(int x, int z, int minY, int maxYExclusive)
    {
        if (maxYExclusive <= minY || maxYExclusive <= 0)
            return Array.Empty<RleSurfaceTransition>();

        minY = Math.Max(0, minY);
        if (maxYExclusive <= minY)
            return Array.Empty<RleSurfaceTransition>();

        var transitions = new List<RleSurfaceTransition>();
        ushort previousType = minY > 0 ? GetVoxelType(x, minY - 1, z) : (ushort)0;
        int firstSection = minY / ColumnHeight;
        int lastSection = (maxYExclusive - 1) / ColumnHeight;
        int chunkX = FloorDiv(x, ColumnWidth);
        int chunkZ = FloorDiv(z, ColumnDepth);
        int localX = FloorMod(x, ColumnWidth);
        int localZ = FloorMod(z, ColumnDepth);

        for (int section = firstSection; section <= lastSection; section++)
        {
            int originY = section * ColumnHeight;
            int localMinY = Math.Max(0, minY - originY);
            int localMaxY = Math.Min(ColumnHeight, maxYExclusive - originY);
            var key = new RleChunkKey(chunkX, section, chunkZ);

            if (_columns.TryGetValue(key, out RleChunkColumn? column))
            {
                column.AppendTransitions(localX, localZ, originY, localMinY, localMaxY, ref previousType, transitions);
            }
            else if (previousType != 0)
            {
                transitions.Add(new RleSurfaceTransition(originY + localMinY, previousType, 0));
                previousType = 0;
            }
        }

        return transitions;
    }

    public void SetBiomeValue(int x, int z, ushort biomeId)
    {
        RleColumnMetadata metadata = GetOrCreateMetadata(new RleWorldColumnKey(x, z));
        metadata.BiomeId = biomeId;
        metadata.HasBiome = true;
    }

    public bool TryGetBiomeValue(int x, int z, out ushort biomeId)
    {
        if (_columnMetadata.TryGetValue(new RleWorldColumnKey(x, z), out RleColumnMetadata? metadata) &&
            metadata.HasBiome)
        {
            biomeId = metadata.BiomeId;
            return true;
        }

        biomeId = 0;
        return false;
    }

    private void AddChunkColumnIndex(RleChunkKey key)
    {
        if (!_indexedChunkXs.Contains(key.X))
            _indexedChunkXs.Add(key.X);

        if (!_indexedChunkZsByX.TryGetValue(key.X, out SortedSet<int>? chunkZs))
            _indexedChunkZsByX.Add(key.X, chunkZs = new SortedSet<int>());
        chunkZs.Add(key.Z);

        var horizontalKey = (key.X, key.Z);
        if (!_indexedSectionsByHorizontal.TryGetValue(horizontalKey, out SortedSet<int>? sections))
            _indexedSectionsByHorizontal.Add(horizontalKey, sections = new SortedSet<int>());
        sections.Add(key.Section);
    }

    private void RemoveChunkColumnIndex(RleChunkKey key)
    {
        var horizontalKey = (key.X, key.Z);
        if (!_indexedSectionsByHorizontal.TryGetValue(horizontalKey, out SortedSet<int>? sections) ||
            !sections.Remove(key.Section) || sections.Count > 0)
            return;

        _indexedSectionsByHorizontal.Remove(horizontalKey);
        if (!_indexedChunkZsByX.TryGetValue(key.X, out SortedSet<int>? chunkZs) ||
            !chunkZs.Remove(key.Z) || chunkZs.Count > 0)
            return;

        _indexedChunkZsByX.Remove(key.X);
        _indexedChunkXs.Remove(key.X);
    }

    private void ClearChunkColumnIndex()
    {
        _indexedChunkXs.Clear();
        _indexedChunkZsByX.Clear();
        _indexedSectionsByHorizontal.Clear();
    }

    private void InvalidateHeightCache(int x, int z)
    {
        if (_columnMetadata.TryGetValue(new RleWorldColumnKey(x, z), out RleColumnMetadata? metadata))
            metadata.HeightValid = false;
    }

    private RleColumnMetadata GetOrCreateMetadata(RleWorldColumnKey key)
    {
        if (!_columnMetadata.TryGetValue(key, out RleColumnMetadata? metadata))
            _columnMetadata.Add(key, metadata = new RleColumnMetadata());
        return metadata;
    }

    public IReadOnlyList<VoxelRegionSnapshot<RleVoxelSpan>> CaptureDirtyRegionSnapshots(bool includeAll)
    {
        IEnumerable<RleChunkKey> keys = includeAll
            ? _columns.Keys.Concat(_regionChanges.GetDirtyRegions()
                .Where(region => region.Resolution == VoxelResolution.WholeBlock)
                .Select(region => new RleChunkKey(region.X, region.Y, region.Z))).Distinct()
            : _regionChanges.GetDirtyRegions()
                .Where(region => region.Resolution == VoxelResolution.WholeBlock)
                .Select(region => new RleChunkKey(region.X, region.Y, region.Z));
        var snapshots = new List<VoxelRegionSnapshot<RleVoxelSpan>>();
        foreach (RleChunkKey key in keys)
        {
            RleVoxelSpan[] spans = _columns.TryGetValue(key, out RleChunkColumn? column)
                ? column.EnumerateSpans(key.X * ColumnWidth, key.Section * ColumnHeight, key.Z * ColumnDepth).ToArray()
                : Array.Empty<RleVoxelSpan>();
            var region = ToRegionKey(key);
            snapshots.Add(new VoxelRegionSnapshot<RleVoxelSpan>(region, _regionChanges.GetVersion(region), spans));
        }
        return snapshots;
    }

    public IReadOnlyList<RleChunkSnapshot> CaptureDirtyChunkSnapshots(bool includeAll) =>
        CaptureDirtyRegionSnapshots(includeAll)
            .Select(snapshot => new RleChunkSnapshot(
                $"{snapshot.Region.X}_{snapshot.Region.Y}_{snapshot.Region.Z}",
                snapshot.Region.X, snapshot.Region.Y, snapshot.Region.Z,
                snapshot.Version, snapshot.Items.ToArray()))
            .ToArray();

    public void AcknowledgeDirtyRegionSnapshots(IEnumerable<VoxelRegionSnapshot<RleVoxelSpan>> snapshots)
    {
        foreach (var snapshot in snapshots)
            _regionChanges.Acknowledge(snapshot.Region, snapshot.Version);
    }

    public void AcknowledgeDirtyChunkSnapshots(IEnumerable<RleChunkSnapshot> snapshots)
    {
        foreach (RleChunkSnapshot snapshot in snapshots)
            _regionChanges.Acknowledge(
                new VoxelRegionKey(VoxelResolution.WholeBlock, snapshot.X, snapshot.Section, snapshot.Z),
                snapshot.Version);
    }

    public void AcknowledgeAllChanges()
    {
        _regionChanges.AcknowledgeAll();
    }

    private void MarkChunkDirty(RleChunkKey key)
    {
        _regionChanges.MarkDirty(ToRegionKey(key));
    }

    /// <summary>
    /// The runs of every occupied x/z column of one section as they are now. Read only:
    /// nothing is copied until the storage writes to the section again.
    /// </summary>
    public Dictionary<int, RleVoxelRun[]> CaptureColumn(ColumnKey key) =>
        _columns.TryGetValue(new RleChunkKey(key.ChunkX, key.Section, key.ChunkZ), out RleChunkColumn? column)
            ? column.Share()
            : new Dictionary<int, RleVoxelRun[]>();

    /// <summary>
    /// What <see cref="SetRuns"/> for every changed column would leave, built beside the
    /// storage. Safe on a worker: <paramref name="before"/> is a captured column table.
    /// </summary>
    public static PreparedSection PrepareSection(
        Dictionary<int, RleVoxelRun[]> before, Dictionary<int, RleVoxelRun[]?> changes)
    {
        var after = new Dictionary<int, RleVoxelRun[]>(before);
        var reverse = new Dictionary<int, RleVoxelRun[]?>(changes.Count);
        long delta = 0;
        foreach ((int index, RleVoxelRun[]? runs) in changes)
        {
            RleVoxelRun[]? old = before.GetValueOrDefault(index);
            if (ReferenceEquals(old, runs) || (old is not null && runs is not null && old.AsSpan().SequenceEqual(runs)))
                continue;
            reverse.Add(index, old);
            delta += RleChunkColumn.CountOccupied(runs) - RleChunkColumn.CountOccupied(old);
            if (runs is null) after.Remove(index);
            else after[index] = runs;
        }
        return new PreparedSection(before, after, reverse, delta);
    }

    /// <summary>
    /// Puts a prepared section in place at once. False, with nothing changed, when the
    /// section was written since it was captured. A section is swapped only once.
    /// </summary>
    public bool TrySwapSection(ColumnKey columnKey, PreparedSection section)
    {
        var key = new RleChunkKey(columnKey.ChunkX, columnKey.Section, columnKey.ChunkZ);
        _columns.TryGetValue(key, out RleChunkColumn? column);
        if (column is null ? section.Before.Count != 0 : !column.Holds(section.Before)) return false;
        if (section.Reverse.Count == 0) return true;
        Journal?.RecordColumns(columnKey, section.Reverse);
        _storedVoxelCount += section.VoxelDelta;
        if (column is null)
        {
            column = new RleChunkColumn();
            _columns.Add(key, column);
            AddChunkColumnIndex(key);
        }
        column.Replace(section.After, column.NonAirVoxelCount + section.VoxelDelta);
        if (column.IsEmpty)
        {
            _columns.Remove(key);
            RemoveChunkColumnIndex(key);
        }
        MarkChunkDirty(key);
        _heightStamps[(key.X, key.Z)] = _heightStamps.GetValueOrDefault((key.X, key.Z)) + 1;
        return true;
    }

    public RleVoxelRun[]? GetRuns(ColumnKey key, int index) =>
        _columns.TryGetValue(new RleChunkKey(key.ChunkX, key.Section, key.ChunkZ), out RleChunkColumn? column)
            ? column.GetRuns(index)
            : null;

    /// <summary>
    /// Swaps in the whole run list of one x/z column (null: all air). The array must
    /// cover the section and is kept: never change it afterwards.
    /// </summary>
    public bool SetRuns(ColumnKey columnKey, int index, RleVoxelRun[]? runs)
    {
        var key = new RleChunkKey(columnKey.ChunkX, columnKey.Section, columnKey.ChunkZ);
        if (!_columns.TryGetValue(key, out RleChunkColumn? column))
        {
            if (runs is null) return false;
            column = new RleChunkColumn();
            _columns.Add(key, column);
            AddChunkColumnIndex(key);
        }

        RleVoxelRun[]? old = column.GetRuns(index);
        if (ReferenceEquals(old, runs) || (old is not null && runs is not null && old.AsSpan().SequenceEqual(runs)))
            return false;
        Journal?.RecordColumn(columnKey, index, old);
        _storedVoxelCount += column.SetRuns(index, runs);
        if (column.IsEmpty)
        {
            _columns.Remove(key);
            RemoveChunkColumnIndex(key);
        }
        MarkChunkDirty(key);
        InvalidateHeightCache(key.X * ColumnWidth + index % ColumnWidth, key.Z * ColumnDepth + index / ColumnWidth);
        return true;
    }

    private static ColumnKey ToColumnKey(RleChunkKey key) => new(key.X, key.Section, key.Z);

    public RleVoxelStorage Clone()
    {
        var clone = new RleVoxelStorage
        {
            _storedVoxelCount = _storedVoxelCount
        };

        foreach (KeyValuePair<RleChunkKey, RleChunkColumn> entry in _columns)
        {
            clone._columns.Add(entry.Key, entry.Value.Clone());
            clone.AddChunkColumnIndex(entry.Key);
        }
        // Heights are a cache the copy fills again when asked: copying one entry per
        // block column made this the slowest step of starting a bulk edit.
        foreach (KeyValuePair<RleWorldColumnKey, RleColumnMetadata> entry in _columnMetadata)
            if (entry.Value.HasBiome) clone._columnMetadata.Add(entry.Key, entry.Value.Clone());
        clone._regionChanges.CopyFrom(_regionChanges);

        return clone;
    }

    public void CopyFrom(RleVoxelStorage source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ReferenceEquals(this, source)) return;

        foreach (RleChunkKey key in _columns.Keys.Concat(source._columns.Keys).Distinct())
        {
            MarkChunkDirty(key);
            if (Journal is null) continue;
            _columns.TryGetValue(key, out RleChunkColumn? before);
            source._columns.TryGetValue(key, out RleChunkColumn? after);
            foreach (int index in (before?.Indices ?? []).Concat(after?.Indices ?? []).Distinct().ToArray())
                Journal.RecordColumn(ToColumnKey(key), index, before?.GetRuns(index));
        }
        _columns.Clear();
        ClearChunkColumnIndex();
        foreach (KeyValuePair<RleChunkKey, RleChunkColumn> entry in source._columns)
        {
            _columns.Add(entry.Key, entry.Value.Clone());
            AddChunkColumnIndex(entry.Key);
        }
        _columnMetadata.Clear();
        foreach (KeyValuePair<RleWorldColumnKey, RleColumnMetadata> entry in source._columnMetadata)
            _columnMetadata.Add(entry.Key, entry.Value.Clone());

        _storedVoxelCount = source._storedVoxelCount;
    }

    public IEnumerable<RleVoxelColumnAddress> EnumerateOccupiedColumnsInRegion(
        int minX, int maxX, int minY, int maxYExclusive, int minZ, int maxZ)
    {
        if (minX > maxX || minZ > maxZ || maxYExclusive <= 0)
            yield break;

        int selectedMinY = Math.Max(0, minY);
        if (maxYExclusive <= selectedMinY)
            yield break;

        int minChunkX = FloorDiv(minX, ColumnWidth);
        int maxChunkX = FloorDiv(maxX, ColumnWidth);
        int minChunkZ = FloorDiv(minZ, ColumnDepth);
        int maxChunkZ = FloorDiv(maxZ, ColumnDepth);
        int firstSection = selectedMinY / ColumnHeight;
        int lastSection = (maxYExclusive - 1) / ColumnHeight;

        // Snapshot each level before yielding. A caller can remove the returned
        // columns between yields without invalidating any live index enumerator.
        int[] chunkXs = _indexedChunkXs.GetViewBetween(minChunkX, maxChunkX).ToArray();
        foreach (int chunkX in chunkXs)
        {
            if (!_indexedChunkZsByX.TryGetValue(chunkX, out SortedSet<int>? indexedChunkZs))
                continue;

            int[] chunkZs = indexedChunkZs.GetViewBetween(minChunkZ, maxChunkZ).ToArray();
            foreach (int chunkZ in chunkZs)
            {
                if (!_indexedSectionsByHorizontal.TryGetValue((chunkX, chunkZ), out SortedSet<int>? indexedSections))
                    continue;

                int[] sections = indexedSections.GetViewBetween(firstSection, lastSection).ToArray();
                var occupiedLocalColumns = new HashSet<int>();
                foreach (int section in sections)
                {
                    var chunkKey = new RleChunkKey(chunkX, section, chunkZ);
                    if (!_columns.TryGetValue(chunkKey, out RleChunkColumn? column))
                        continue;

                    int sectionOriginY = section * ColumnHeight;
                    int localMinY = Math.Max(0, selectedMinY - sectionOriginY);
                    int localMaxY = Math.Min(ColumnHeight, maxYExclusive - sectionOriginY);
                    if (localMaxY <= localMinY)
                        continue;

                    foreach (int localColumn in column.CaptureOccupiedLocalColumnIndices(localMinY, localMaxY))
                        occupiedLocalColumns.Add(localColumn);
                }

                int[] orderedLocalColumns = occupiedLocalColumns.ToArray();
                Array.Sort(orderedLocalColumns);
                foreach (int localColumn in orderedLocalColumns)
                {
                    int x = chunkX * ColumnWidth + localColumn % ColumnWidth;
                    int z = chunkZ * ColumnDepth + localColumn / ColumnWidth;
                    if (x >= minX && x <= maxX && z >= minZ && z <= maxZ)
                        yield return new RleVoxelColumnAddress(x, z);
                }
            }
        }
    }

    public RleVoxelSpan[] CaptureOccupiedSpansInColumn(int x, int z, int minY, int maxYExclusive)
    {
        if (maxYExclusive <= 0 || maxYExclusive <= minY)
            return Array.Empty<RleVoxelSpan>();

        int selectedMinY = Math.Max(0, minY);
        if (maxYExclusive <= selectedMinY)
            return Array.Empty<RleVoxelSpan>();

        int chunkX = FloorDiv(x, ColumnWidth);
        int chunkZ = FloorDiv(z, ColumnDepth);
        if (!_indexedSectionsByHorizontal.TryGetValue((chunkX, chunkZ), out SortedSet<int>? indexedSections))
            return Array.Empty<RleVoxelSpan>();

        int firstSection = selectedMinY / ColumnHeight;
        int lastSection = (maxYExclusive - 1) / ColumnHeight;
        int[] sections = indexedSections.GetViewBetween(firstSection, lastSection).ToArray();
        if (sections.Length == 0)
            return Array.Empty<RleVoxelSpan>();

        int localX = FloorMod(x, ColumnWidth);
        int localZ = FloorMod(z, ColumnDepth);
        var spans = new List<RleVoxelSpan>();
        foreach (int section in sections)
        {
            if (!_columns.TryGetValue(new RleChunkKey(chunkX, section, chunkZ), out RleChunkColumn? column))
                continue;

            int sectionOriginY = section * ColumnHeight;
            int localMinY = Math.Max(0, selectedMinY - sectionOriginY);
            int localMaxY = Math.Min(ColumnHeight, maxYExclusive - sectionOriginY);
            if (localMaxY <= localMinY)
                continue;

            column.AppendOccupiedSpans(
                localX, localZ, x, z, sectionOriginY,
                localMinY, localMaxY, spans);
        }

        return spans.ToArray();
    }

    public IEnumerable<RleVoxelSpan> EnumerateOccupiedSpansInRegion(
        int minX, int maxX, int minY, int maxYExclusive, int minZ, int maxZ)
    {
        foreach (RleVoxelColumnAddress column in EnumerateOccupiedColumnsInRegion(
            minX, maxX, minY, maxYExclusive, minZ, maxZ))
        {
            // Capture each column's runs before yielding so the caller can clear
            // them without invalidating the underlying RLE/index enumerators.
            RleVoxelSpan[] spans = CaptureOccupiedSpansInColumn(
                column.X, column.Z, minY, maxYExclusive);
            foreach (RleVoxelSpan span in spans)
                yield return span;
        }
    }

    public IEnumerable<RleVoxelSpan> EnumerateSpans()
    {
        foreach (KeyValuePair<RleChunkKey, RleChunkColumn> entry in _columns)
        {
            int originX = entry.Key.X * ColumnWidth;
            int originY = entry.Key.Section * ColumnHeight;
            int originZ = entry.Key.Z * ColumnDepth;
            foreach (RleVoxelSpan span in entry.Value.EnumerateSpans(originX, originY, originZ))
                yield return span;
        }
    }

    public IEnumerable<RleStoredVoxel> EnumerateVoxels()
    {
        foreach (RleVoxelSpan span in EnumerateSpans())
            for (int offset = 0; offset < span.Length; offset++)
                yield return new RleStoredVoxel(span.X, span.StartY + offset, span.Z, span.VoxelType);
    }

    public void Clear()
    {
        foreach (RleChunkKey key in _columns.Keys.ToArray())
        {
            MarkChunkDirty(key);
            if (Journal is null) continue;
            foreach (int index in _columns[key].Indices)
                Journal.RecordColumn(ToColumnKey(key), index, _columns[key].GetRuns(index));
        }
        _columns.Clear();
        ClearChunkColumnIndex();
        _columnMetadata.Clear();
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

        int indexedChunkCount = 0;
        foreach (KeyValuePair<(int X, int Z), SortedSet<int>> entry in _indexedSectionsByHorizontal)
        {
            if (entry.Value.Count == 0 ||
                !_indexedChunkZsByX.TryGetValue(entry.Key.X, out SortedSet<int>? chunkZs) ||
                !chunkZs.Contains(entry.Key.Z))
            {
                error = "The horizontal chunk index contains an invalid X/Z entry.";
                return false;
            }

            foreach (int section in entry.Value)
            {
                indexedChunkCount++;
                if (!_columns.ContainsKey(new RleChunkKey(entry.Key.X, section, entry.Key.Z)))
                {
                    error = "The horizontal chunk index references a missing chunk section.";
                    return false;
                }
            }
        }

        if (indexedChunkCount != _columns.Count || _indexedChunkXs.Count != _indexedChunkZsByX.Count)
        {
            error = "The horizontal chunk index does not cover the allocated chunk sections exactly.";
            return false;
        }

        foreach (KeyValuePair<int, SortedSet<int>> entry in _indexedChunkZsByX)
        {
            if (!_indexedChunkXs.Contains(entry.Key) || entry.Value.Count == 0)
            {
                error = "The horizontal chunk index contains an empty X entry.";
                return false;
            }

            foreach (int chunkZ in entry.Value)
            {
                if (!_indexedSectionsByHorizontal.ContainsKey((entry.Key, chunkZ)))
                {
                    error = "The horizontal chunk index contains a Z entry without sections.";
                    return false;
                }
            }
        }

        error = string.Empty;
        return true;
    }

    private static VoxelRegionKey ToRegionKey(RleChunkKey key) =>
        new(VoxelResolution.WholeBlock, key.X, key.Section, key.Z);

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
    private readonly record struct RleColumnKey(RleChunkKey Chunk, int LocalX, int LocalZ);
    private readonly record struct RleWorldColumnKey(int X, int Z);

    private sealed class RleColumnMetadata
    {
        public bool HeightValid { get; set; }
        public int Height { get; set; } = -1;
        public int HeightLimit { get; set; }
        public int HeightStamp { get; set; }
        public bool HasBiome { get; set; }
        public ushort BiomeId { get; set; }

        // A copy works its heights out again.
        public RleColumnMetadata Clone() => new()
        {
            HasBiome = HasBiome,
            BiomeId = BiomeId
        };
    }
}

internal sealed class RleChunkColumn
{
    // The arrays are never changed, only replaced: clones, undo steps and workers share them.
    private Dictionary<int, RleVoxelRun[]> _runs = new();
    // A snapshot or a clone reads the same table: copy it before writing.
    private bool _shared;

    public Dictionary<int, RleVoxelRun[]> Share()
    {
        _shared = true;
        return _runs;
    }

    public bool Holds(Dictionary<int, RleVoxelRun[]> runs) => ReferenceEquals(_runs, runs);

    public void Replace(Dictionary<int, RleVoxelRun[]> runs, long count)
    {
        _runs = runs;
        _shared = false;
        NonAirVoxelCount = count;
    }

    private void Own()
    {
        if (!_shared) return;
        _runs = new Dictionary<int, RleVoxelRun[]>(_runs);
        _shared = false;
    }

    public IEnumerable<int> Indices => _runs.Keys;
    public RleVoxelRun[]? GetRuns(int index) => _runs.GetValueOrDefault(index);

    /// <summary>Replaces one column and returns the change of the voxel count.</summary>
    public long SetRuns(int index, RleVoxelRun[]? runs)
    {
        long delta = (runs is null ? 0 : CountOccupied(runs)) -
            (_runs.TryGetValue(index, out RleVoxelRun[]? old) ? CountOccupied(old) : 0);
        Own();
        if (runs is null) _runs.Remove(index);
        else _runs[index] = runs;
        NonAirVoxelCount += delta;
        return delta;
    }

    internal static int CountOccupied(RleVoxelRun[]? runs)
    {
        if (runs is null) return 0;
        int count = 0;
        foreach (RleVoxelRun run in runs)
            if (run.VoxelType != 0) count += run.RunLength;
        return count;
    }

    public long NonAirVoxelCount { get; private set; }
    public bool IsEmpty => NonAirVoxelCount == 0;

    public long StoredRunCount
    {
        get
        {
            long count = 0;
            foreach (RleVoxelRun[] runs in _runs.Values)
                count += runs.Length;
            return count;
        }
    }

    public ushort GetVoxelType(int x, int y, int z)
    {
        if (!_runs.TryGetValue(GetColumnIndex(x, z), out RleVoxelRun[]? runs))
            return 0;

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
        _runs.TryGetValue(columnIndex, out RleVoxelRun[]? existing);
        ushort previousType = existing is null ? (ushort)0 : GetVoxelType(x, y, z);
        if (previousType == voxelType) return false;

        List<RleVoxelRun> runs = existing is null
            ? [new RleVoxelRun(0, RleVoxelStorage.ColumnHeight)]
            : [.. existing];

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

        Own();
        if (runs.Count == 1 && runs[0].VoxelType == 0 && runs[0].RunLength == RleVoxelStorage.ColumnHeight)
            _runs.Remove(columnIndex);
        else
            _runs[columnIndex] = [.. runs];

        return true;
    }

    public int GetHighestOccupiedY(int x, int z, int maxLocalYExclusive)
    {
        if ((uint)maxLocalYExclusive > RleVoxelStorage.ColumnHeight ||
            !_runs.TryGetValue(GetColumnIndex(x, z), out RleVoxelRun[]? runs))
            return -1;

        int cursor = RleVoxelStorage.ColumnHeight;
        for (int index = runs.Length - 1; index >= 0; index--)
        {
            RleVoxelRun run = runs[index];
            int runStart = cursor - run.RunLength;
            int clippedEnd = Math.Min(cursor, maxLocalYExclusive);
            if (run.VoxelType != 0 && clippedEnd > runStart)
                return clippedEnd - 1;
            cursor = runStart;
            if (cursor <= 0) break;
        }

        return -1;
    }

    public void AppendTransitions(
        int x,
        int z,
        int originY,
        int minLocalY,
        int maxLocalY,
        ref ushort previousType,
        List<RleSurfaceTransition> transitions)
    {
        if (!_runs.TryGetValue(GetColumnIndex(x, z), out RleVoxelRun[]? runs))
        {
            if (previousType != 0)
            {
                transitions.Add(new RleSurfaceTransition(originY + minLocalY, previousType, 0));
                previousType = 0;
            }
            return;
        }

        int cursor = 0;
        foreach (RleVoxelRun run in runs)
        {
            if (cursor >= maxLocalY) break;
            int runEnd = cursor + run.RunLength;

            if (cursor < minLocalY)
            {
                if (runEnd > minLocalY)
                    previousType = run.VoxelType;
            }
            else if (run.VoxelType != previousType)
            {
                transitions.Add(new RleSurfaceTransition(originY + cursor, previousType, run.VoxelType));
                previousType = run.VoxelType;
            }

            cursor = runEnd;
        }
    }

    public int SetVoxelSpan(
        int x,
        int z,
        int startY,
        int length,
        ushort voxelType,
        out int occupancyDelta)
    {
        occupancyDelta = 0;
        if (length <= 0 || startY < 0 || startY + length > RleVoxelStorage.ColumnHeight)
            return 0;

        int columnIndex = GetColumnIndex(x, z);
        _runs.TryGetValue(columnIndex, out RleVoxelRun[]? existing);
        if (existing is null && voxelType == 0)
            return 0;

        List<RleVoxelRun> runs = existing is null
            ? [new RleVoxelRun(0, RleVoxelStorage.ColumnHeight)]
            : [.. existing];

        int endY = startY + length;
        int cursor = 0;
        int occupiedBefore = 0;
        int sameTypeCount = 0;
        foreach (RleVoxelRun run in runs)
        {
            int runEnd = cursor + run.RunLength;
            int overlap = Math.Max(0, Math.Min(endY, runEnd) - Math.Max(startY, cursor));
            if (overlap > 0)
            {
                if (run.VoxelType != 0) occupiedBefore += overlap;
                if (run.VoxelType == voxelType) sameTypeCount += overlap;
            }
            cursor = runEnd;
            if (cursor >= endY) break;
        }

        int changedCount = length - sameTypeCount;
        if (changedCount == 0)
            return 0;

        int startIndex = SplitAt(runs, startY);
        int endIndex = SplitAt(runs, endY);
        runs.RemoveRange(startIndex, endIndex - startIndex);
        runs.Insert(startIndex, new RleVoxelRun(voxelType, (ushort)length));
        MergeAllRuns(runs);

        occupancyDelta = (voxelType == 0 ? 0 : length) - occupiedBefore;
        NonAirVoxelCount += occupancyDelta;

        Own();
        if (runs.Count == 1 && runs[0].VoxelType == 0 && runs[0].RunLength == RleVoxelStorage.ColumnHeight)
            _runs.Remove(columnIndex);
        else
            _runs[columnIndex] = [.. runs];

        return changedCount;
    }

    private static int SplitAt(List<RleVoxelRun> runs, int position)
    {
        if (position <= 0) return 0;

        int cursor = 0;
        for (int index = 0; index < runs.Count; index++)
        {
            int runEnd = cursor + runs[index].RunLength;
            if (position == cursor) return index;
            if (position == runEnd) return index + 1;
            if (position > cursor && position < runEnd)
            {
                RleVoxelRun run = runs[index];
                int firstLength = position - cursor;
                int secondLength = runEnd - position;
                runs[index] = new RleVoxelRun(run.VoxelType, (ushort)firstLength);
                runs.Insert(index + 1, new RleVoxelRun(run.VoxelType, (ushort)secondLength));
                return index + 1;
            }
            cursor = runEnd;
        }

        return runs.Count;
    }

    private static void MergeAllRuns(List<RleVoxelRun> runs)
    {
        for (int index = 0; index + 1 < runs.Count;)
        {
            RleVoxelRun current = runs[index];
            RleVoxelRun next = runs[index + 1];
            if (current.VoxelType == next.VoxelType)
            {
                runs[index] = new RleVoxelRun(
                    current.VoxelType,
                    (ushort)(current.RunLength + next.RunLength));
                runs.RemoveAt(index + 1);
            }
            else
            {
                index++;
            }
        }
    }

    public int SetVoxelTypes(
        int x,
        int z,
        IReadOnlyList<(int Y, ushort VoxelType)> updates,
        out int occupancyDelta)
    {
        occupancyDelta = 0;
        if (updates.Count == 0) return 0;

        int columnIndex = GetColumnIndex(x, z);
        _runs.TryGetValue(columnIndex, out RleVoxelRun[]? existingRuns);

        var currentTypes = new ushort[RleVoxelStorage.ColumnHeight];
        int beforeCount = 0;
        if (existingRuns is not null)
        {
            int y = 0;
            foreach (RleVoxelRun run in existingRuns)
            {
                if (run.VoxelType != 0)
                {
                    Array.Fill(currentTypes, run.VoxelType, y, run.RunLength);
                    beforeCount += run.RunLength;
                }
                y += run.RunLength;
            }
        }

        ushort[] updatedTypes = (ushort[])currentTypes.Clone();
        var touched = new bool[RleVoxelStorage.ColumnHeight];
        foreach ((int y, ushort voxelType) in updates)
        {
            if ((uint)y >= RleVoxelStorage.ColumnHeight) continue;
            updatedTypes[y] = voxelType;
            touched[y] = true;
        }

        int changedCount = 0;
        int afterCount = 0;
        for (int y = 0; y < RleVoxelStorage.ColumnHeight; y++)
        {
            if (touched[y] && currentTypes[y] != updatedTypes[y])
                changedCount++;
            if (updatedTypes[y] != 0)
                afterCount++;
        }

        if (changedCount == 0) return 0;

        occupancyDelta = afterCount - beforeCount;
        NonAirVoxelCount += occupancyDelta;

        Own();
        if (afterCount == 0)
        {
            _runs.Remove(columnIndex);
            return changedCount;
        }

        var rebuiltRuns = new List<RleVoxelRun>();
        ushort runType = updatedTypes[0];
        int runLength = 1;
        for (int y = 1; y < updatedTypes.Length; y++)
        {
            if (updatedTypes[y] == runType)
            {
                runLength++;
                continue;
            }

            rebuiltRuns.Add(new RleVoxelRun(runType, (ushort)runLength));
            runType = updatedTypes[y];
            runLength = 1;
        }
        rebuiltRuns.Add(new RleVoxelRun(runType, (ushort)runLength));
        _runs[columnIndex] = [.. rebuiltRuns];

        return changedCount;
    }

    public long EstimatedBytes => 256 + _runs.Values.Sum(runs => 56L + 4L * runs.Length);

    public RleChunkColumn Clone()
    {
        _shared = true;
        return new RleChunkColumn
        {
            NonAirVoxelCount = NonAirVoxelCount,
            _runs = _runs,
            _shared = true
        };
    }

    public int[] CaptureOccupiedLocalColumnIndices(int minLocalY, int maxLocalYExclusive)
    {
        if (minLocalY < 0 || maxLocalYExclusive > RleVoxelStorage.ColumnHeight || maxLocalYExclusive <= minLocalY)
            return Array.Empty<int>();

        var occupiedColumns = new List<int>();
        foreach (KeyValuePair<int, RleVoxelRun[]> entry in _runs)
        {
            int cursor = 0;
            foreach (RleVoxelRun run in entry.Value)
            {
                int runEnd = cursor + run.RunLength;
                if (run.VoxelType != 0 && runEnd > minLocalY && cursor < maxLocalYExclusive)
                {
                    occupiedColumns.Add(entry.Key);
                    break;
                }

                cursor = runEnd;
                if (cursor >= maxLocalYExclusive)
                    break;
            }
        }

        return occupiedColumns.ToArray();
    }

    public void AppendOccupiedSpans(
        int localX,
        int localZ,
        int worldX,
        int worldZ,
        int originY,
        int minLocalY,
        int maxLocalYExclusive,
        List<RleVoxelSpan> target)
    {
        if (!_runs.TryGetValue(GetColumnIndex(localX, localZ), out RleVoxelRun[]? runs))
            return;

        int cursor = 0;
        foreach (RleVoxelRun run in runs)
        {
            if (cursor >= maxLocalYExclusive)
                break;

            int runEnd = cursor + run.RunLength;
            if (run.VoxelType != 0 && runEnd > minLocalY && cursor < maxLocalYExclusive)
            {
                int clippedStart = Math.Max(cursor, minLocalY);
                int clippedEnd = Math.Min(runEnd, maxLocalYExclusive);
                if (clippedEnd > clippedStart)
                {
                    target.Add(new RleVoxelSpan(
                        worldX, worldZ, originY + clippedStart,
                        clippedEnd - clippedStart, run.VoxelType));
                }
            }

            cursor = runEnd;
        }
    }

    public IEnumerable<RleVoxelSpan> EnumerateSpans(int originX, int originY, int originZ)
    {
        foreach (KeyValuePair<int, RleVoxelRun[]> entry in _runs)
        {
            int localX = entry.Key % RleVoxelStorage.ColumnWidth;
            int localZ = entry.Key / RleVoxelStorage.ColumnWidth;
            int localY = 0;
            foreach (RleVoxelRun run in entry.Value)
            {
                if (run.VoxelType != 0)
                    yield return new RleVoxelSpan(originX + localX, originZ + localZ,
                        originY + localY, run.RunLength, run.VoxelType);
                localY += run.RunLength;
            }
        }
    }

    public IEnumerable<RleStoredVoxel> EnumerateVoxels(int originX, int originY, int originZ)
    {
        foreach (KeyValuePair<int, RleVoxelRun[]> entry in _runs)
        {
            int columnIndex = entry.Key;
            RleVoxelRun[] runs = entry.Value;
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

        foreach (RleVoxelRun[] runs in _runs.Values)
        {
            if (runs.Length == 0) return false;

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

            if (runs.Length == 1 && runs[0].VoxelType == 0)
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
