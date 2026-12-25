namespace VoxelForge.Native;

/// <summary>
/// Key for a 64³ hierarchy region. Arithmetic right-shift gives floor division
/// for signed coordinates because the region edge is a power of two.
/// </summary>
internal readonly record struct HierarchicalVoxelChunkKey(int X, int Y, int Z)
{
    public const int Shift = 6;
    public const int Size = 1 << Shift;
    public const int Mask = Size - 1;

    public long WorldOriginX => (long)X * Size;
    public long WorldOriginY => (long)Y * Size;
    public long WorldOriginZ => (long)Z * Size;

    public static HierarchicalVoxelAddress FromWorld(int x, int y, int z) =>
        new(new HierarchicalVoxelChunkKey(x >> Shift, y >> Shift, z >> Shift),
            x & Mask, y & Mask, z & Mask);
}

/// <summary>
/// A world voxel mapped to its owning 64³ region and a local coordinate in [0, 63].
/// Local coordinates are ordered X/Y/Z; linear storage is X-fastest, then Z, then Y.
/// </summary>
internal readonly record struct HierarchicalVoxelAddress(
    HierarchicalVoxelChunkKey Chunk,
    int LocalX,
    int LocalY,
    int LocalZ)
{
    public long WorldX => Chunk.WorldOriginX + LocalX;
    public long WorldY => Chunk.WorldOriginY + LocalY;
    public long WorldZ => Chunk.WorldOriginZ + LocalZ;
}

/// <summary>
/// Inclusive local-space bounds of changed voxels in one 64³ region.
/// </summary>
internal readonly record struct HierarchicalVoxelBounds(
    int MinX, int MinY, int MinZ,
    int MaxX, int MaxY, int MaxZ)
{
    public static HierarchicalVoxelBounds Single(int x, int y, int z) =>
        new(x, y, z, x, y, z);

    public HierarchicalVoxelBounds Include(int x, int y, int z) =>
        new(Math.Min(MinX, x), Math.Min(MinY, y), Math.Min(MinZ, z),
            Math.Max(MaxX, x), Math.Max(MaxY, y), Math.Max(MaxZ, z));

    public bool Contains(int x, int y, int z) =>
        x >= MinX && x <= MaxX &&
        y >= MinY && y <= MaxY &&
        z >= MinZ && z <= MaxZ;
}

/// <summary>
/// Mutable, synchronized CPU representation of one 64³ region. Occupancy is
/// bit-packed at voxel, 2³, and 8³ levels; the region root represents the 64³
/// level. Material ID zero is reserved for empty space.
///
/// The summary counters make parent-mask updates O(1) per changed voxel.
/// Call CaptureSnapshot before handing data to background workers.
/// </summary>
internal sealed class HierarchicalVoxelChunk
{
    public const int Edge = HierarchicalVoxelChunkKey.Size;
    public const int VoxelCount = Edge * Edge * Edge;
    public const int TwoCellEdge = Edge / 2;
    public const int TwoCellCount = TwoCellEdge * TwoCellEdge * TwoCellEdge;
    public const int EightCellEdge = Edge / 8;
    public const int EightCellCount = EightCellEdge * EightCellEdge * EightCellEdge;

    private const int DenseMaterialPromotionThreshold = 8192;
    private const int VoxelWordCount = VoxelCount / 64;
    private const int TwoCellWordCount = TwoCellCount / 64;
    private const int EightCellWordCount = EightCellCount / 64;

    private readonly object _sync = new();
    // Empty read-only regions do not allocate the packed hierarchy. All five
    // arrays are created together on the first occupied voxel and released again
    // when the last voxel is removed.
    private ulong[]? _voxelOccupancy;
    private ulong[]? _twoCellOccupancy;
    private ulong[]? _eightCellOccupancy;
    private byte[]? _twoCellVoxelCounts;
    private byte[]? _eightCellTwoCounts;

    private Dictionary<int, ushort>? _sparseMaterialIds;
    private ushort[]? _denseMaterialIds;
    private int _occupiedVoxelCount;
    private ushort _occupiedEightCellCount;
    private long _revision;
    private HierarchicalVoxelBounds? _dirtyBounds;

    public HierarchicalVoxelChunk(HierarchicalVoxelChunkKey key) => Key = key;

    public HierarchicalVoxelChunkKey Key { get; }

    public int OccupiedVoxelCount
    {
        get { lock (_sync) return _occupiedVoxelCount; }
    }

    public int OccupiedEightCellCount
    {
        get { lock (_sync) return _occupiedEightCellCount; }
    }

    public bool IsEmpty
    {
        get { lock (_sync) return _occupiedVoxelCount == 0; }
    }

    public long Revision
    {
        get { lock (_sync) return _revision; }
    }

    /// <summary>
    /// Sets a local voxel. Material zero removes the voxel. Returns false when
    /// the requested material already matches the stored value.
    /// </summary>
    public bool SetVoxel(int x, int y, int z, ushort materialId)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));

        lock (_sync)
        {
            int voxelIndex = GetVoxelIndex(x, y, z);
            ushort previous = GetMaterialNoLock(voxelIndex);
            if (previous == materialId)
                return false;

            if (previous == 0 && materialId != 0)
            {
                EnsureOccupancyStorageNoLock();
                SetBit(_voxelOccupancy!, voxelIndex);
                _occupiedVoxelCount++;
                UpdateParentCountsNoLock(x, y, z, occupied: true);
            }
            else if (previous != 0 && materialId == 0)
            {
                ClearBit(_voxelOccupancy!, voxelIndex);
                _occupiedVoxelCount--;
                UpdateParentCountsNoLock(x, y, z, occupied: false);
            }

            SetMaterialNoLock(voxelIndex, materialId);
            if (_occupiedVoxelCount == 0)
                ReleaseOccupancyStorageNoLock();
            _dirtyBounds = _dirtyBounds is { } bounds
                ? bounds.Include(x, y, z)
                : HierarchicalVoxelBounds.Single(x, y, z);
            _revision = checked(_revision + 1);
            return true;
        }
    }

    public bool IsVoxelOccupied(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));
        lock (_sync)
            return _voxelOccupancy is { } occupancy &&
                IsBitSet(occupancy, GetVoxelIndex(x, y, z));
    }

    public ushort GetMaterialId(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));
        lock (_sync)
            return GetMaterialNoLock(GetVoxelIndex(x, y, z));
    }

    /// <summary>
    /// Returns the largest empty hierarchy cell containing this voxel (64, 8,
    /// or 2), or 1 when the fine cell must be tested. Material is populated only
    /// at level 1. A single lock keeps the level and material from mixing revisions.
    /// </summary>
    public int GetTraversalStepSize(int x, int y, int z, out ushort materialId)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));

        lock (_sync)
        {
            materialId = 0;
            if (_occupiedVoxelCount == 0)
                return HierarchicalVoxelChunkKey.Size;
            if (!IsBitSet(_eightCellOccupancy!, GetEightCellIndex(x, y, z)))
                return 8;
            if (!IsBitSet(_twoCellOccupancy!, GetTwoCellIndex(x, y, z)))
                return 2;

            materialId = GetMaterialNoLock(GetVoxelIndex(x, y, z));
            return 1;
        }
    }

    /// <summary>Tests the 2³ cell containing the supplied local voxel coordinate.</summary>
    public bool IsTwoCellOccupied(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));
        lock (_sync)
            return _twoCellOccupancy is { } occupancy &&
                IsBitSet(occupancy, GetTwoCellIndex(x, y, z));
    }

    /// <summary>Tests the 8³ cell containing the supplied local voxel coordinate.</summary>
    public bool IsEightCellOccupied(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));
        lock (_sync)
            return _eightCellOccupancy is { } occupancy &&
                IsBitSet(occupancy, GetEightCellIndex(x, y, z));
    }

    /// <summary>
    /// Tests an inclusive local-space AABB using the 8³ and 2³ occupancy
    /// summaries before reading fine voxel bits in partially covered groups.
    /// </summary>
    public bool IntersectsOccupiedBox(
        int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ)
    {
        ValidateLocalCoordinate(minX, nameof(minX));
        ValidateLocalCoordinate(minY, nameof(minY));
        ValidateLocalCoordinate(minZ, nameof(minZ));
        ValidateLocalCoordinate(maxX, nameof(maxX));
        ValidateLocalCoordinate(maxY, nameof(maxY));
        ValidateLocalCoordinate(maxZ, nameof(maxZ));
        if (minX > maxX || minY > maxY || minZ > maxZ)
            throw new ArgumentException("Occupied-box bounds must be ordered.");

        lock (_sync)
        {
            if (_occupiedVoxelCount == 0)
                return false;

            for (int groupY = minY >> 3; groupY <= maxY >> 3; groupY++)
            for (int groupZ = minZ >> 3; groupZ <= maxZ >> 3; groupZ++)
            for (int groupX = minX >> 3; groupX <= maxX >> 3; groupX++)
            {
                int eightIndex = groupX + EightCellEdge * (groupZ + EightCellEdge * groupY);
                if (!IsBitSet(_eightCellOccupancy!, eightIndex))
                    continue;

                int groupMinX = groupX << 3;
                int groupMinY = groupY << 3;
                int groupMinZ = groupZ << 3;
                if (minX <= groupMinX && maxX >= groupMinX + 7 &&
                    minY <= groupMinY && maxY >= groupMinY + 7 &&
                    minZ <= groupMinZ && maxZ >= groupMinZ + 7)
                    return true;

                int overlapMinX = Math.Max(minX, groupMinX);
                int overlapMinY = Math.Max(minY, groupMinY);
                int overlapMinZ = Math.Max(minZ, groupMinZ);
                int overlapMaxX = Math.Min(maxX, groupMinX + 7);
                int overlapMaxY = Math.Min(maxY, groupMinY + 7);
                int overlapMaxZ = Math.Min(maxZ, groupMinZ + 7);

                for (int group2Y = overlapMinY >> 1; group2Y <= overlapMaxY >> 1; group2Y++)
                for (int group2Z = overlapMinZ >> 1; group2Z <= overlapMaxZ >> 1; group2Z++)
                for (int group2X = overlapMinX >> 1; group2X <= overlapMaxX >> 1; group2X++)
                {
                    int twoIndex = group2X + TwoCellEdge * (group2Z + TwoCellEdge * group2Y);
                    if (!IsBitSet(_twoCellOccupancy!, twoIndex))
                        continue;

                    int twoMinX = group2X << 1;
                    int twoMinY = group2Y << 1;
                    int twoMinZ = group2Z << 1;
                    if (overlapMinX <= twoMinX && overlapMaxX >= twoMinX + 1 &&
                        overlapMinY <= twoMinY && overlapMaxY >= twoMinY + 1 &&
                        overlapMinZ <= twoMinZ && overlapMaxZ >= twoMinZ + 1)
                        return true;

                    int voxelMinX = Math.Max(overlapMinX, twoMinX);
                    int voxelMinY = Math.Max(overlapMinY, twoMinY);
                    int voxelMinZ = Math.Max(overlapMinZ, twoMinZ);
                    int voxelMaxX = Math.Min(overlapMaxX, twoMinX + 1);
                    int voxelMaxY = Math.Min(overlapMaxY, twoMinY + 1);
                    int voxelMaxZ = Math.Min(overlapMaxZ, twoMinZ + 1);
                    for (int y = voxelMinY; y <= voxelMaxY; y++)
                    for (int z = voxelMinZ; z <= voxelMaxZ; z++)
                    for (int x = voxelMinX; x <= voxelMaxX; x++)
                        if (IsBitSet(_voxelOccupancy!, GetVoxelIndex(x, y, z)))
                            return true;
                }
            }
            return false;
        }
    }

    /// <summary>Tests the 64³ root cell for this region.</summary>
    public bool Is64CellOccupied
    {
        get { lock (_sync) return _occupiedEightCellCount != 0; }
    }

    /// <summary>
    /// Captures a complete immutable worker snapshot. Dirty bounds remain pending
    /// so multiple readers can capture independently.
    /// </summary>
    public HierarchicalVoxelChunkSnapshot CaptureSnapshot()
    {
        lock (_sync)
            return CreateSnapshotNoLock(_dirtyBounds);
    }

    /// <summary>
    /// Captures a complete immutable snapshot and atomically consumes the current
    /// accumulated dirty bounds. This is intended for a single change-stream owner.
    /// </summary>
    public HierarchicalVoxelChunkSnapshot CaptureSnapshotAndClearDirtyBounds()
    {
        lock (_sync)
        {
            HierarchicalVoxelChunkSnapshot snapshot = CreateSnapshotNoLock(_dirtyBounds);
            _dirtyBounds = null;
            return snapshot;
        }
    }

    private HierarchicalVoxelChunkSnapshot CreateSnapshotNoLock(HierarchicalVoxelBounds? dirtyBounds) =>
        new(
            Key,
            _revision,
            _occupiedVoxelCount,
            _occupiedEightCellCount,
            dirtyBounds,
            _voxelOccupancy is null ? new ulong[VoxelWordCount] : (ulong[])_voxelOccupancy.Clone(),
            _twoCellOccupancy is null ? new ulong[TwoCellWordCount] : (ulong[])_twoCellOccupancy.Clone(),
            _eightCellOccupancy is null ? new ulong[EightCellWordCount] : (ulong[])_eightCellOccupancy.Clone(),
            _denseMaterialIds is null ? null : (ushort[])_denseMaterialIds.Clone(),
            _sparseMaterialIds is null
                ? null
                : new Dictionary<int, ushort>(_sparseMaterialIds));

    /// <summary>
    /// Clears mutation tracking after legacy backing data has hydrated this region.
    /// Hydration establishes the baseline; only edits made after that point are dirty.
    /// </summary>
    internal void ResetTrackingAfterHydration()
    {
        lock (_sync)
        {
            _revision = 0;
            _dirtyBounds = null;
        }
    }

    private void UpdateParentCountsNoLock(int x, int y, int z, bool occupied)
    {
        int twoIndex = GetTwoCellIndex(x, y, z);
        int eightIndex = GetEightCellIndex(x, y, z);

        if (occupied)
        {
            byte previousTwoCount = _twoCellVoxelCounts![twoIndex]++;
            if (previousTwoCount != 0)
                return;

            SetBit(_twoCellOccupancy!, twoIndex);
            byte previousEightCount = _eightCellTwoCounts![eightIndex]++;
            if (previousEightCount != 0)
                return;

            SetBit(_eightCellOccupancy!, eightIndex);
            _occupiedEightCellCount++;
            return;
        }

        byte nextTwoCount = --_twoCellVoxelCounts![twoIndex];
        if (nextTwoCount != 0)
            return;

        ClearBit(_twoCellOccupancy!, twoIndex);
        byte nextEightCount = --_eightCellTwoCounts![eightIndex];
        if (nextEightCount != 0)
            return;

        ClearBit(_eightCellOccupancy!, eightIndex);
        _occupiedEightCellCount--;
    }

    private void EnsureOccupancyStorageNoLock()
    {
        _voxelOccupancy ??= new ulong[VoxelWordCount];
        _twoCellOccupancy ??= new ulong[TwoCellWordCount];
        _eightCellOccupancy ??= new ulong[EightCellWordCount];
        _twoCellVoxelCounts ??= new byte[TwoCellCount];
        _eightCellTwoCounts ??= new byte[EightCellCount];
    }

    private void ReleaseOccupancyStorageNoLock()
    {
        _voxelOccupancy = null;
        _twoCellOccupancy = null;
        _eightCellOccupancy = null;
        _twoCellVoxelCounts = null;
        _eightCellTwoCounts = null;
    }

    internal int AllocatedOccupancyStorageBytes
    {
        get
        {
            lock (_sync)
                return checked(
                    (_voxelOccupancy?.Length ?? 0) * sizeof(ulong) +
                    (_twoCellOccupancy?.Length ?? 0) * sizeof(ulong) +
                    (_eightCellOccupancy?.Length ?? 0) * sizeof(ulong) +
                    (_twoCellVoxelCounts?.Length ?? 0) * sizeof(byte) +
                    (_eightCellTwoCounts?.Length ?? 0) * sizeof(byte));
        }
    }

    private ushort GetMaterialNoLock(int voxelIndex)
    {
        if (_denseMaterialIds is not null)
            return _denseMaterialIds[voxelIndex];

        return _sparseMaterialIds is not null &&
               _sparseMaterialIds.TryGetValue(voxelIndex, out ushort materialId)
            ? materialId
            : (ushort)0;
    }

    private void SetMaterialNoLock(int voxelIndex, ushort materialId)
    {
        if (_denseMaterialIds is not null)
        {
            _denseMaterialIds[voxelIndex] = materialId;
            if (_occupiedVoxelCount == 0)
                _denseMaterialIds = null;
            return;
        }

        if (materialId == 0)
        {
            if (_sparseMaterialIds is null)
                return;

            _sparseMaterialIds.Remove(voxelIndex);
            if (_sparseMaterialIds.Count == 0)
                _sparseMaterialIds = null;
            return;
        }

        Dictionary<int, ushort> sparse = _sparseMaterialIds ??= new();
        sparse[voxelIndex] = materialId;
        if (sparse.Count < DenseMaterialPromotionThreshold)
            return;

        var dense = new ushort[VoxelCount];
        foreach (KeyValuePair<int, ushort> entry in sparse)
            dense[entry.Key] = entry.Value;
        _denseMaterialIds = dense;
        _sparseMaterialIds = null;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int GetVoxelIndex(int x, int y, int z) =>
        x + Edge * (z + Edge * y);

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int GetTwoCellIndex(int x, int y, int z) =>
        (x >> 1) + TwoCellEdge * ((z >> 1) + TwoCellEdge * (y >> 1));

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int GetEightCellIndex(int x, int y, int z) =>
        (x >> 3) + EightCellEdge * ((z >> 3) + EightCellEdge * (y >> 3));

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool IsBitSet(ulong[] words, int index) =>
        (words[index >> 6] & (1UL << (index & 63))) != 0;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void SetBit(ulong[] words, int index) =>
        words[index >> 6] |= 1UL << (index & 63);

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void ClearBit(ulong[] words, int index) =>
        words[index >> 6] &= ~(1UL << (index & 63));

    private static void ValidateLocalCoordinate(int value, string parameterName)
    {
        if ((uint)value >= Edge)
            throw new ArgumentOutOfRangeException(parameterName, value,
                $"Local voxel coordinates must be in the range [0, {Edge - 1}].");
    }
}

/// <summary>
/// Immutable copy of one hierarchical region for background preparation. Its
/// data cannot be changed through the public API; copy methods are provided for
/// later GPU packing without exposing writable backing arrays.
/// </summary>
internal sealed class HierarchicalVoxelChunkSnapshot
{
    private readonly ulong[] _voxelOccupancy;
    private readonly ulong[] _twoCellOccupancy;
    private readonly ulong[] _eightCellOccupancy;
    private readonly ushort[]? _denseMaterialIds;
    private readonly Dictionary<int, ushort>? _sparseMaterialIds;

    internal HierarchicalVoxelChunkSnapshot(
        HierarchicalVoxelChunkKey key,
        long revision,
        int occupiedVoxelCount,
        ushort occupiedEightCellCount,
        HierarchicalVoxelBounds? dirtyBounds,
        ulong[] voxelOccupancy,
        ulong[] twoCellOccupancy,
        ulong[] eightCellOccupancy,
        ushort[]? denseMaterialIds,
        Dictionary<int, ushort>? sparseMaterialIds)
    {
        Key = key;
        Revision = revision;
        OccupiedVoxelCount = occupiedVoxelCount;
        OccupiedEightCellCount = occupiedEightCellCount;
        DirtyBounds = dirtyBounds;
        _voxelOccupancy = voxelOccupancy;
        _twoCellOccupancy = twoCellOccupancy;
        _eightCellOccupancy = eightCellOccupancy;
        _denseMaterialIds = denseMaterialIds;
        _sparseMaterialIds = sparseMaterialIds;
    }

    public HierarchicalVoxelChunkKey Key { get; }
    public long Revision { get; }
    public int OccupiedVoxelCount { get; }
    public int OccupiedEightCellCount { get; }
    public bool IsEmpty => OccupiedVoxelCount == 0;
    public bool Is64CellOccupied => OccupiedEightCellCount != 0;
    public HierarchicalVoxelBounds? DirtyBounds { get; }

    public bool IsVoxelOccupied(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));
        return IsBitSet(_voxelOccupancy, GetVoxelIndex(x, y, z));
    }

    public ushort GetMaterialId(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));

        int index = GetVoxelIndex(x, y, z);
        if (_denseMaterialIds is not null)
            return _denseMaterialIds[index];
        return _sparseMaterialIds is not null &&
               _sparseMaterialIds.TryGetValue(index, out ushort materialId)
            ? materialId
            : (ushort)0;
    }

    public bool IsTwoCellOccupied(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));
        return IsBitSet(_twoCellOccupancy, GetTwoCellIndex(x, y, z));
    }

    public bool IsEightCellOccupied(int x, int y, int z)
    {
        ValidateLocalCoordinate(x, nameof(x));
        ValidateLocalCoordinate(y, nameof(y));
        ValidateLocalCoordinate(z, nameof(z));
        return IsBitSet(_eightCellOccupancy, GetEightCellIndex(x, y, z));
    }

    public void CopyVoxelOccupancyTo(Span<ulong> destination) =>
        CopyWords(_voxelOccupancy, destination);

    public void CopyTwoCellOccupancyTo(Span<ulong> destination) =>
        CopyWords(_twoCellOccupancy, destination);

    public void CopyEightCellOccupancyTo(Span<ulong> destination) =>
        CopyWords(_eightCellOccupancy, destination);

    public void CopyMaterialIdsTo(Span<ushort> destination)
    {
        if (destination.Length < HierarchicalVoxelChunk.VoxelCount)
            throw new ArgumentException("Destination must hold one material ID per voxel.", nameof(destination));

        Span<ushort> target = destination[..HierarchicalVoxelChunk.VoxelCount];
        target.Clear();
        if (_denseMaterialIds is not null)
        {
            _denseMaterialIds.CopyTo(target);
            return;
        }

        if (_sparseMaterialIds is null)
            return;
        foreach (KeyValuePair<int, ushort> entry in _sparseMaterialIds)
            target[entry.Key] = entry.Value;
    }

    private static void CopyWords(ulong[] source, Span<ulong> destination)
    {
        if (destination.Length < source.Length)
            throw new ArgumentException("Destination is smaller than the packed hierarchy level.", nameof(destination));
        source.CopyTo(destination);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int GetVoxelIndex(int x, int y, int z) =>
        x + HierarchicalVoxelChunk.Edge * (z + HierarchicalVoxelChunk.Edge * y);

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int GetTwoCellIndex(int x, int y, int z) =>
        (x >> 1) + HierarchicalVoxelChunk.TwoCellEdge *
        ((z >> 1) + HierarchicalVoxelChunk.TwoCellEdge * (y >> 1));

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int GetEightCellIndex(int x, int y, int z) =>
        (x >> 3) + HierarchicalVoxelChunk.EightCellEdge *
        ((z >> 3) + HierarchicalVoxelChunk.EightCellEdge * (y >> 3));

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool IsBitSet(ulong[] words, int index) =>
        (words[index >> 6] & (1UL << (index & 63))) != 0;

    private static void ValidateLocalCoordinate(int value, string parameterName)
    {
        if ((uint)value >= HierarchicalVoxelChunk.Edge)
            throw new ArgumentOutOfRangeException(parameterName, value,
                $"Local voxel coordinates must be in the range [0, {HierarchicalVoxelChunk.Edge - 1}].");
    }
}
