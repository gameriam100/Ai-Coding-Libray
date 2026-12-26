namespace VoxelForge.Native;

/// <summary>Inclusive bounds in global microvoxel coordinates.</summary>
internal readonly record struct MicroVoxelRegionBounds(
    int MinX, int MinY, int MinZ,
    int MaxX, int MaxY, int MaxZ)
{
    public long CellCount
    {
        get
        {
            Validate();
            return checked(
                checked(((long)MaxX - MinX + 1L) * ((long)MaxY - MinY + 1L)) *
                ((long)MaxZ - MinZ + 1L));
        }
    }

    public bool Contains(int x, int y, int z) =>
        x >= MinX && x <= MaxX &&
        y >= MinY && y <= MaxY &&
        z >= MinZ && z <= MaxZ;

    public bool Intersects(MicroVoxelRegionBounds other) =>
        MinX <= other.MaxX && MaxX >= other.MinX &&
        MinY <= other.MaxY && MaxY >= other.MinY &&
        MinZ <= other.MaxZ && MaxZ >= other.MinZ;

    public bool TryIntersect(MicroVoxelRegionBounds other, out MicroVoxelRegionBounds intersection)
    {
        int minX = Math.Max(MinX, other.MinX);
        int minY = Math.Max(MinY, other.MinY);
        int minZ = Math.Max(MinZ, other.MinZ);
        int maxX = Math.Min(MaxX, other.MaxX);
        int maxY = Math.Min(MaxY, other.MaxY);
        int maxZ = Math.Min(MaxZ, other.MaxZ);
        if (minX > maxX || minY > maxY || minZ > maxZ)
        {
            intersection = default;
            return false;
        }

        intersection = new MicroVoxelRegionBounds(minX, minY, minZ, maxX, maxY, maxZ);
        return true;
    }

    public void Validate()
    {
        if (MinX > MaxX || MinY > MaxY || MinZ > MaxZ)
            throw new ArgumentException("Microvoxel region bounds must be ordered on all three axes.");
    }
}

internal enum MicroVoxelRegionKind : byte
{
    UniformMaterial = 1,
    RepeatedPattern = 2
}

/// <summary>
/// Immutable compressed microvoxel region. Repeated patterns are 16³ occupancy/material
/// templates tiled from a fixed global origin; arrays are copied on construction and
/// never exposed for mutation.
/// </summary>
internal sealed class MicroVoxelRegionDescriptor
{
    public const int PatternEdge = 16;
    public const int PatternCellCount = PatternEdge * PatternEdge * PatternEdge;
    public const int PatternWordCount = PatternCellCount / 64;

    private readonly ulong[]? _occupancy;
    private readonly ushort[]? _materials;
    private readonly ushort[]? _fullPageMaterialTemplate;

    public MicroVoxelRegionBounds Bounds { get; }
    public MicroVoxelRegionKind Kind { get; }
    public ushort UniformMaterialId { get; }
    public int PatternOriginX { get; }
    public int PatternOriginY { get; }
    public int PatternOriginZ { get; }
    private int PatternOccupiedCount { get; }

    private MicroVoxelRegionDescriptor(
        MicroVoxelRegionBounds bounds,
        ushort uniformMaterialId)
    {
        bounds.Validate();
        if (uniformMaterialId == 0)
            throw new ArgumentOutOfRangeException(nameof(uniformMaterialId));

        Bounds = bounds;
        Kind = MicroVoxelRegionKind.UniformMaterial;
        UniformMaterialId = uniformMaterialId;
    }

    private MicroVoxelRegionDescriptor(
        MicroVoxelRegionBounds bounds,
        int patternOriginX,
        int patternOriginY,
        int patternOriginZ,
        ReadOnlySpan<ulong> occupancy,
        ReadOnlySpan<ushort> materials)
        : this(bounds, patternOriginX, patternOriginY, patternOriginZ,
            occupancy.ToArray(), materials.ToArray(), validateTemplate: true, patternOccupiedCount: 0)
    {
    }

    private MicroVoxelRegionDescriptor(
        MicroVoxelRegionBounds bounds,
        int patternOriginX,
        int patternOriginY,
        int patternOriginZ,
        ulong[] occupancy,
        ushort[] materials,
        bool validateTemplate,
        int patternOccupiedCount)
    {
        bounds.Validate();
        if (occupancy.Length != PatternWordCount)
            throw new ArgumentException($"A repeated 16³ occupancy pattern must contain {PatternWordCount} words.", nameof(occupancy));
        if (materials.Length != PatternCellCount)
            throw new ArgumentException($"A repeated 16³ material pattern must contain {PatternCellCount} entries.", nameof(materials));

        if (validateTemplate)
        {
            patternOccupiedCount = 0;
            for (int i = 0; i < PatternWordCount; i++)
            {
                ulong bits = occupancy[i];
                while (bits != 0)
                {
                    int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                    int index = (i << 6) + bit;
                    if (materials[index] == 0)
                        throw new ArgumentException("Every occupied pattern position must have a nonzero material ID.", nameof(materials));
                    patternOccupiedCount++;
                    bits &= bits - 1;
                }
            }
            if (patternOccupiedCount == 0)
                throw new ArgumentException("An empty repeated pattern should be represented by no region.", nameof(occupancy));
        }
        else if (patternOccupiedCount <= 0 || patternOccupiedCount > PatternCellCount)
        {
            throw new ArgumentOutOfRangeException(nameof(patternOccupiedCount));
        }

        Bounds = bounds;
        Kind = MicroVoxelRegionKind.RepeatedPattern;
        PatternOriginX = patternOriginX;
        PatternOriginY = patternOriginY;
        PatternOriginZ = patternOriginZ;
        PatternOccupiedCount = patternOccupiedCount;
        // The public factory snapshots caller-owned spans. Split descriptors share
        // these arrays because the template is immutable after construction.
        _occupancy = occupancy;
        _materials = materials;
        _fullPageMaterialTemplate = new ushort[PatternCellCount];
        int phaseX = FloorMod(-(long)patternOriginX, PatternEdge);
        int phaseY = FloorMod(-(long)patternOriginY, PatternEdge);
        int phaseZ = FloorMod(-(long)patternOriginZ, PatternEdge);
        for (int y = 0; y < PatternEdge; y++)
        for (int z = 0; z < PatternEdge; z++)
        for (int x = 0; x < PatternEdge; x++)
        {
            int patternX = (phaseX + x) & 15;
            int patternY = (phaseY + y) & 15;
            int patternZ = (phaseZ + z) & 15;
            int patternIndex = (patternY * PatternEdge + patternZ) * PatternEdge + patternX;
            if ((occupancy[patternIndex >> 6] & (1UL << (patternIndex & 63))) != 0)
                _fullPageMaterialTemplate[(y * PatternEdge + z) * PatternEdge + x] = materials[patternIndex];
        }
    }

    /// <summary>
    /// Rough bytes held by a set of regions. What <paramref name="counted"/> already
    /// has (the same set, region or pattern, kept by another undo step) is free.
    /// </summary>
    internal static long EstimatedBytes(IReadOnlyList<MicroVoxelRegionDescriptor> regions, ISet<object> counted)
    {
        if (!counted.Add(regions)) return 0;
        long bytes = 8L * regions.Count;
        foreach (MicroVoxelRegionDescriptor region in regions)
        {
            if (!counted.Add(region)) continue;
            bytes += 96;
            if (region._occupancy is null) continue;
            // Every region owns its page template; split regions share the pattern.
            bytes += PatternCellCount * sizeof(ushort);
            if (counted.Add(region._occupancy))
                bytes += PatternWordCount * sizeof(ulong) + PatternCellCount * sizeof(ushort);
        }
        return bytes;
    }

    public static MicroVoxelRegionDescriptor Uniform(
        MicroVoxelRegionBounds bounds,
        ushort materialId) =>
        new(bounds, materialId);

    public static MicroVoxelRegionDescriptor Repeated(
        MicroVoxelRegionBounds bounds,
        int patternOriginX,
        int patternOriginY,
        int patternOriginZ,
        ReadOnlySpan<ulong> occupancy,
        ReadOnlySpan<ushort> materials) =>
        new(bounds, patternOriginX, patternOriginY, patternOriginZ, occupancy, materials);

    public bool TryGetMaterial(int x, int y, int z, out ushort materialId)
    {
        if (!Bounds.Contains(x, y, z))
        {
            materialId = 0;
            return false;
        }

        if (Kind == MicroVoxelRegionKind.UniformMaterial)
        {
            materialId = UniformMaterialId;
            return true;
        }

        int localX = FloorMod((long)x - PatternOriginX, PatternEdge);
        int localY = FloorMod((long)y - PatternOriginY, PatternEdge);
        int localZ = FloorMod((long)z - PatternOriginZ, PatternEdge);
        int index = (localY * PatternEdge + localZ) * PatternEdge + localX;
        if ((_occupancy![index >> 6] & (1UL << (index & 63))) == 0)
        {
            materialId = 0;
            return false;
        }

        materialId = _materials![index];
        return true;
    }

    /// <summary>
    /// Copies one globally aligned 16³ microvoxel page into caller-owned storage.
    /// Full repeated pages reuse the descriptor's precomputed translated template;
    /// only boundary pages need clipping work.
    /// </summary>
    internal int CopyPageMaterials(int pageX, int pageY, int pageZ, Span<ushort> destination)
    {
        if (destination.Length != PatternCellCount)
            throw new ArgumentException($"A page buffer must contain exactly {PatternCellCount} material entries.", nameof(destination));

        MicroVoxelRegionBounds page = GetPageBounds(pageX, pageY, pageZ);
        if (!Bounds.TryIntersect(page, out MicroVoxelRegionBounds clipped))
        {
            destination.Clear();
            return 0;
        }

        if (Kind == MicroVoxelRegionKind.UniformMaterial)
        {
            destination.Clear();
            for (int y = clipped.MinY; ; y++)
            {
                for (int z = clipped.MinZ; ; z++)
                {
                    int localY = (int)((long)y - (long)pageY * PatternEdge);
                    int localZ = (int)((long)z - (long)pageZ * PatternEdge);
                    int startX = (int)((long)clipped.MinX - (long)pageX * PatternEdge);
                    int endX = (int)((long)clipped.MaxX - (long)pageX * PatternEdge);
                    int row = (localY * PatternEdge + localZ) * PatternEdge;
                    destination.Slice(row + startX, endX - startX + 1).Fill(UniformMaterialId);
                    if (z == clipped.MaxZ) break;
                }
                if (y == clipped.MaxY) break;
            }
            return checked((int)clipped.CellCount);
        }

        _fullPageMaterialTemplate!.AsSpan().CopyTo(destination);
        if (Bounds.Contains(page.MinX, page.MinY, page.MinZ) &&
            Bounds.Contains(page.MaxX, page.MaxY, page.MaxZ))
            return PatternOccupiedCount;

        int occupied = 0;
        long pageMinX = (long)pageX * PatternEdge;
        long pageMinY = (long)pageY * PatternEdge;
        long pageMinZ = (long)pageZ * PatternEdge;
        for (int y = 0; y < PatternEdge; y++)
        for (int z = 0; z < PatternEdge; z++)
        for (int x = 0; x < PatternEdge; x++)
        {
            long globalX = pageMinX + x;
            long globalY = pageMinY + y;
            long globalZ = pageMinZ + z;
            int index = (y * PatternEdge + z) * PatternEdge + x;
            if (globalX < int.MinValue || globalX > int.MaxValue ||
                globalY < int.MinValue || globalY > int.MaxValue ||
                globalZ < int.MinValue || globalZ > int.MaxValue ||
                !Bounds.Contains((int)globalX, (int)globalY, (int)globalZ))
            {
                destination[index] = 0;
            }
            else if (destination[index] != 0)
            {
                occupied++;
            }
        }
        return occupied;
    }

    /// <summary>Copies the canonical 16³ repeated-pattern template for stable persistence.</summary>
    internal void CopyPatternTemplate(Span<ulong> occupancy, Span<ushort> materials)
    {
        if (Kind != MicroVoxelRegionKind.RepeatedPattern)
            throw new InvalidOperationException("Uniform descriptors do not have a repeated pattern template.");
        if (occupancy.Length != PatternWordCount || materials.Length != PatternCellCount)
            throw new ArgumentException("Pattern snapshot buffers have invalid dimensions.");
        _occupancy!.AsSpan().CopyTo(occupancy);
        _materials!.AsSpan().CopyTo(materials);
    }

    /// <summary>Copies the immutable contents of any fully covered 16³ page.</summary>
    internal void CopyFullPageMaterialTemplate(Span<ushort> destination)
    {
        if (destination.Length != PatternCellCount)
            throw new ArgumentException($"A page buffer must contain exactly {PatternCellCount} material entries.", nameof(destination));
        if (Kind == MicroVoxelRegionKind.UniformMaterial)
            destination.Fill(UniformMaterialId);
        else
            _fullPageMaterialTemplate!.AsSpan().CopyTo(destination);
    }

    /// <summary>Returns as soon as one occupied pattern cell intersects the query.</summary>
    internal bool IntersectsOccupied(MicroVoxelRegionBounds bounds)
    {
        if (!Bounds.TryIntersect(bounds, out MicroVoxelRegionBounds clipped))
            return false;
        if (Kind == MicroVoxelRegionKind.UniformMaterial)
            return true;

        for (int wordIndex = 0; wordIndex < PatternWordCount; wordIndex++)
        {
            ulong bits = _occupancy![wordIndex];
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                int index = (wordIndex << 6) + bit;
                int localX = index % PatternEdge;
                int localZ = (index / PatternEdge) % PatternEdge;
                int localY = index / (PatternEdge * PatternEdge);
                if (CountOccurrences(clipped.MinX, clipped.MaxX, PatternOriginX, localX) != 0 &&
                    CountOccurrences(clipped.MinY, clipped.MaxY, PatternOriginY, localY) != 0 &&
                    CountOccurrences(clipped.MinZ, clipped.MaxZ, PatternOriginZ, localZ) != 0)
                    return true;
                bits &= bits - 1;
            }
        }
        return false;
    }

    public long CountOccupied(MicroVoxelRegionBounds bounds)
    {
        if (!Bounds.TryIntersect(bounds, out MicroVoxelRegionBounds clipped))
            return 0;

        if (Kind == MicroVoxelRegionKind.UniformMaterial)
            return clipped.CellCount;

        if ((long)clipped.MaxX - clipped.MinX + 1L == PatternEdge &&
            (long)clipped.MaxY - clipped.MinY + 1L == PatternEdge &&
            (long)clipped.MaxZ - clipped.MinZ + 1L == PatternEdge)
            return PatternOccupiedCount;

        long width = (long)clipped.MaxX - clipped.MinX + 1L;
        long height = (long)clipped.MaxY - clipped.MinY + 1L;
        long depth = (long)clipped.MaxZ - clipped.MinZ + 1L;
        if (width % PatternEdge == 0 && height % PatternEdge == 0 && depth % PatternEdge == 0)
            return checked(PatternOccupiedCount * checked(
                checked(width / PatternEdge * (height / PatternEdge)) * (depth / PatternEdge)));

        long total = 0;
        for (int wordIndex = 0; wordIndex < PatternWordCount; wordIndex++)
        {
            ulong bits = _occupancy![wordIndex];
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                int index = (wordIndex << 6) + bit;
                int localX = index % PatternEdge;
                int localZ = (index / PatternEdge) % PatternEdge;
                int localY = index / (PatternEdge * PatternEdge);

                long xCount = CountOccurrences(clipped.MinX, clipped.MaxX, PatternOriginX, localX);
                if (xCount != 0)
                {
                    long yCount = CountOccurrences(clipped.MinY, clipped.MaxY, PatternOriginY, localY);
                    if (yCount != 0)
                    {
                        long zCount = CountOccurrences(clipped.MinZ, clipped.MaxZ, PatternOriginZ, localZ);
                        total = checked(total + checked(checked(xCount * yCount) * zCount));
                    }
                }

                bits &= bits - 1;
            }
        }
        return total;
    }

    internal MicroVoxelRegionDescriptor WithBounds(MicroVoxelRegionBounds bounds) =>
        Kind == MicroVoxelRegionKind.UniformMaterial
            ? Uniform(bounds, UniformMaterialId)
            : new MicroVoxelRegionDescriptor(
                bounds, PatternOriginX, PatternOriginY, PatternOriginZ,
                _occupancy!, _materials!, validateTemplate: false, patternOccupiedCount: PatternOccupiedCount);

    private static MicroVoxelRegionBounds GetPageBounds(int pageX, int pageY, int pageZ)
    {
        long minX = (long)pageX * PatternEdge;
        long minY = (long)pageY * PatternEdge;
        long minZ = (long)pageZ * PatternEdge;
        if (minX < int.MinValue || minY < int.MinValue || minZ < int.MinValue ||
            minX > int.MaxValue || minY > int.MaxValue || minZ > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(pageX), "Page coordinates must map to the signed microvoxel coordinate range.");
        return new MicroVoxelRegionBounds(
            (int)minX, (int)minY, (int)minZ,
            (int)Math.Min(int.MaxValue, minX + PatternEdge - 1L),
            (int)Math.Min(int.MaxValue, minY + PatternEdge - 1L),
            (int)Math.Min(int.MaxValue, minZ + PatternEdge - 1L));
    }

    private static long CountOccurrences(int min, int max, int origin, int local)
    {
        long first = CeilingDivide((long)min - origin - local, PatternEdge);
        long last = FloorDivide((long)max - origin - local, PatternEdge);
        return last < first ? 0 : checked(last - first + 1L);
    }

    private static long FloorDivide(long value, int divisor)
    {
        long quotient = value / divisor;
        long remainder = value % divisor;
        return remainder < 0 ? quotient - 1L : quotient;
    }

    private static long CeilingDivide(long value, int divisor) =>
        -FloorDivide(-value, divisor);

    private static int FloorMod(long value, int divisor)
    {
        long remainder = value % divisor;
        return (int)(remainder < 0 ? remainder + divisor : remainder);
    }
}

internal sealed class MicroVoxelPageMaterialization
{
    public ulong[] Occupancy { get; }
    public ushort[] Materials { get; }
    public int Count { get; }

    internal MicroVoxelPageMaterialization(ulong[] occupancy, ushort[] materials, int count)
    {
        Occupancy = occupancy;
        Materials = materials;
        Count = count;
    }
}

/// <summary>
/// One published, immutable set of regions with a grid over it (built on first use), so
/// that asking about one place does not walk thousands of regions.
/// </summary>
internal sealed class RegionSnapshot(MicroVoxelRegionDescriptor[] items, long cells)
{
    private const int CellShift = 8; // 256 microvoxels: one render chunk
    private const int WideCells = 64;
    private Grid? _grid;

    public MicroVoxelRegionDescriptor[] Items { get; } = items;
    public long Cells { get; } = cells;

    private sealed class Grid
    {
        public readonly Dictionary<(int, int, int), List<MicroVoxelRegionDescriptor>> Buckets = new();
        /// <summary>Regions over very many buckets are always looked at.</summary>
        public readonly List<MicroVoxelRegionDescriptor> Wide = [];
    }

    private Grid Index()
    {
        if (Volatile.Read(ref _grid) is { } ready) return ready;
        var grid = new Grid();
        foreach (MicroVoxelRegionDescriptor region in Items)
        {
            MicroVoxelRegionBounds b = region.Bounds;
            if (Buckets(b) > WideCells) { grid.Wide.Add(region); continue; }
            for (int y = b.MinY >> CellShift; y <= b.MaxY >> CellShift; y++)
            for (int z = b.MinZ >> CellShift; z <= b.MaxZ >> CellShift; z++)
            for (int x = b.MinX >> CellShift; x <= b.MaxX >> CellShift; x++)
            {
                if (!grid.Buckets.TryGetValue((x, y, z), out List<MicroVoxelRegionDescriptor>? bucket))
                    grid.Buckets[(x, y, z)] = bucket = [];
                bucket.Add(region);
            }
        }
        // Two threads may both build it; either result is right.
        Volatile.Write(ref _grid, grid);
        return grid;
    }

    private static double Buckets(MicroVoxelRegionBounds b) =>
        ((b.MaxX >> CellShift) - (double)(b.MinX >> CellShift) + 1) *
        ((b.MaxY >> CellShift) - (double)(b.MinY >> CellShift) + 1) *
        ((b.MaxZ >> CellShift) - (double)(b.MinZ >> CellShift) + 1);

    /// <summary>The regions that may hold the cell.</summary>
    public IEnumerable<MicroVoxelRegionDescriptor> Near(int x, int y, int z)
    {
        if (Items.Length <= 8) return Items;
        Grid grid = Index();
        List<MicroVoxelRegionDescriptor>? bucket = grid.Buckets.GetValueOrDefault((x >> CellShift, y >> CellShift, z >> CellShift));
        if (grid.Wide.Count == 0) return bucket ?? (IEnumerable<MicroVoxelRegionDescriptor>)[];
        return bucket is null ? grid.Wide : bucket.Concat(grid.Wide);
    }

    /// <summary>The regions that may intersect the box, each once.</summary>
    public IEnumerable<MicroVoxelRegionDescriptor> Near(MicroVoxelRegionBounds bounds)
    {
        if (Items.Length <= 8) return Items;
        double asked = Buckets(bounds);
        if (asked > WideCells) return Items;
        if (asked == 1) return Near(bounds.MinX, bounds.MinY, bounds.MinZ);
        Grid grid = Index();
        var found = new HashSet<MicroVoxelRegionDescriptor>(ReferenceEqualityComparer.Instance);
        for (int y = bounds.MinY >> CellShift; y <= bounds.MaxY >> CellShift; y++)
        for (int z = bounds.MinZ >> CellShift; z <= bounds.MaxZ >> CellShift; z++)
        for (int x = bounds.MinX >> CellShift; x <= bounds.MaxX >> CellShift; x++)
            if (grid.Buckets.TryGetValue((x, y, z), out List<MicroVoxelRegionDescriptor>? bucket))
                found.UnionWith(bucket);
        found.UnionWith(grid.Wide);
        return found;
    }
}

/// <summary>
/// Non-overlapping compressed region index. Materializing a page removes only that
/// page's intersection from each descriptor and returns a bounded 16³ payload.
/// </summary>
internal sealed class MicroVoxelRegionStore
{
    public const int PageEdge = 16;
    public const int PageCellCount = PageEdge * PageEdge * PageEdge;
    public const int OccupancyWordCount = PageCellCount / 64;

    private readonly List<MicroVoxelRegionDescriptor> _regions = new();
    private RegionSnapshot _published = new([], 0);
    private long _occupiedCount;

    /// <summary>Records the published set before it first changes (undo).</summary>
    public EditStep? Journal;

    public int RegionCount => _regions.Count;
    public long OccupiedCount => _occupiedCount;

    public IReadOnlyList<MicroVoxelRegionDescriptor> CaptureDescriptors() =>
        Volatile.Read(ref _published).Items;

    public IReadOnlyList<MicroVoxelRegionDescriptor> CaptureDescriptors(MicroVoxelRegionBounds bounds)
    {
        var found = new List<MicroVoxelRegionDescriptor>();
        foreach (MicroVoxelRegionDescriptor region in Volatile.Read(ref _published).Near(bounds))
            if (region.IntersectsOccupied(bounds)) found.Add(region);
        return found;
    }

    /// <summary>
    /// Replaces the whole set with one already known to be valid (no overlaps, the
    /// given number of occupied cells), such as an undo step or a set built off-thread.
    /// </summary>
    public void Swap(MicroVoxelRegionDescriptor[] regions, long occupied)
    {
        _regions.Clear();
        _regions.AddRange(regions);
        _occupiedCount = occupied;
        PublishSnapshot(regions);
    }

    /// <summary>Adds many descriptors at once, checking overlaps once.</summary>
    public void AddDescriptors(IReadOnlyList<MicroVoxelRegionDescriptor> descriptors)
    {
        if (descriptors.Count != 0) ReplaceAll(_regions.Concat(descriptors));
    }

    public void Clear()
    {
        _regions.Clear();
        _occupiedCount = 0;
        PublishSnapshot();
    }

    /// <summary>
    /// Atomically replaces the descriptor set. Single-page descriptors are checked
    /// in page-local buckets, so restoring many generated pages is linear rather
    /// than rescanning the entire accumulated descriptor list for each insert.
    /// </summary>
    public void ReplaceAll(IEnumerable<MicroVoxelRegionDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        MicroVoxelRegionDescriptor[] candidate = descriptors.ToArray();
        if (candidate.Any(descriptor => descriptor is null))
            throw new ArgumentException("A compressed region descriptor cannot be null.", nameof(descriptors));

        ValidateNonOverlapping(candidate);
        long occupiedCount = 0;
        foreach (MicroVoxelRegionDescriptor descriptor in candidate)
        {
            descriptor.Bounds.Validate();
            long count = descriptor.CountOccupied(descriptor.Bounds);
            if (count == 0)
                throw new ArgumentException("An empty descriptor cannot be stored.", nameof(descriptors));
            occupiedCount = checked(occupiedCount + count);
        }

        _regions.Clear();
        _regions.AddRange(candidate);
        _occupiedCount = occupiedCount;
        PublishSnapshot();
    }

    public void AddDescriptor(MicroVoxelRegionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        EnsureNoOverlap(descriptor.Bounds);
        long count = descriptor.CountOccupied(descriptor.Bounds);
        if (count == 0)
            throw new ArgumentException("An empty descriptor cannot be stored.", nameof(descriptor));
        long nextOccupiedCount = checked(_occupiedCount + count);
        _regions.Add(descriptor);
        _occupiedCount = nextOccupiedCount;
        PublishSnapshot();
    }

    public bool Intersects(MicroVoxelRegionBounds bounds)
    {
        foreach (MicroVoxelRegionDescriptor region in Volatile.Read(ref _published).Near(bounds))
            if (region.Bounds.Intersects(bounds)) return true;
        return false;
    }

    public bool HasOccupiedIn(MicroVoxelRegionBounds bounds)
    {
        foreach (MicroVoxelRegionDescriptor region in Volatile.Read(ref _published).Near(bounds))
            if (region.IntersectsOccupied(bounds)) return true;
        return false;
    }

    /// <summary>
    /// Removes occupied descriptor cells inside a bounded selection without
    /// materializing pages or expanding repeated patterns. Intersected descriptors
    /// are split into at most six immutable remainder slabs.
    /// </summary>
    public long RemoveOccupied(MicroVoxelRegionBounds bounds)
    {
        bounds.Validate();
        MicroVoxelRegionDescriptor[] affected = _regions
            .Where(region => region.IntersectsOccupied(bounds))
            .ToArray();
        if (affected.Length == 0)
            return 0;

        long removedCount = 0;
        foreach (MicroVoxelRegionDescriptor descriptor in affected)
        {
            if (!descriptor.Bounds.TryIntersect(bounds, out MicroVoxelRegionBounds intersection))
                continue;

            removedCount = checked(removedCount + descriptor.CountOccupied(intersection));
        }

        if (removedCount == 0)
            return 0;

        foreach (MicroVoxelRegionDescriptor descriptor in affected)
        {
            _regions.Remove(descriptor);
            if (descriptor.Bounds.TryIntersect(bounds, out MicroVoxelRegionBounds intersection))
                AddRemainder(descriptor, intersection);
            else
                _regions.Add(descriptor);
        }

        _occupiedCount = checked(_occupiedCount - removedCount);
        if (_occupiedCount < 0)
            throw new InvalidOperationException("Compressed microvoxel occupancy count became negative.");

        PublishSnapshot();
        return removedCount;
    }

    /// <summary>
    /// Cuts whole 16³ pages out of every region, also where a region holds no cell, so
    /// that new regions can take their place.
    /// </summary>
    public void CutPages(IReadOnlyList<MicroVoxelRegionBounds> pages)
    {
        if (pages.Count == 0 || _regions.Count == 0) return;
        var byPage = new Dictionary<(int X, int Y, int Z), MicroVoxelRegionBounds>(pages.Count);
        foreach (MicroVoxelRegionBounds page in pages)
            byPage[(FloorDiv16(page.MinX), FloorDiv16(page.MinY), FloorDiv16(page.MinZ))] = page;

        MicroVoxelRegionDescriptor[] before = _regions.ToArray();
        _regions.Clear();
        var cuts = new List<MicroVoxelRegionBounds>();
        bool changed = false;
        foreach (MicroVoxelRegionDescriptor region in before)
        {
            MicroVoxelRegionBounds bounds = region.Bounds;
            int minX = FloorDiv16(bounds.MinX), minY = FloorDiv16(bounds.MinY), minZ = FloorDiv16(bounds.MinZ);
            int maxX = FloorDiv16(bounds.MaxX), maxY = FloorDiv16(bounds.MaxY), maxZ = FloorDiv16(bounds.MaxZ);
            cuts.Clear();
            if ((double)(maxX - minX + 1L) * (maxY - minY + 1L) * (maxZ - minZ + 1L) <= byPage.Count)
            {
                for (int y = minY; y <= maxY; y++)
                for (int z = minZ; z <= maxZ; z++)
                for (int x = minX; x <= maxX; x++)
                    if (byPage.TryGetValue((x, y, z), out MicroVoxelRegionBounds page)) cuts.Add(page);
            }
            else
            {
                foreach (MicroVoxelRegionBounds page in byPage.Values)
                    if (bounds.Intersects(page)) cuts.Add(page);
            }

            int first = _regions.Count;
            _regions.Add(region);
            foreach (MicroVoxelRegionBounds cut in cuts)
                for (int i = _regions.Count - 1; i >= first; i--)
                {
                    MicroVoxelRegionDescriptor part = _regions[i];
                    if (!part.Bounds.TryIntersect(cut, out MicroVoxelRegionBounds intersection)) continue;
                    _regions.RemoveAt(i);
                    _occupiedCount -= part.CountOccupied(intersection);
                    AddRemainder(part, intersection);
                    changed = true;
                }
        }
        if (changed) PublishSnapshot();
    }

    public bool TryGetMaterial(int x, int y, int z, out ushort materialId)
    {
        foreach (MicroVoxelRegionDescriptor region in Volatile.Read(ref _published).Near(x, y, z))
        {
            if (region.TryGetMaterial(x, y, z, out materialId))
                return true;
        }

        materialId = 0;
        return false;
    }

    public void AddUniform(MicroVoxelRegionBounds bounds, ushort materialId)
    {
        bounds.Validate();
        EnsureNoOverlap(bounds);
        var descriptor = MicroVoxelRegionDescriptor.Uniform(bounds, materialId);
        long count = descriptor.CountOccupied(bounds);
        long nextOccupiedCount = checked(_occupiedCount + count);
        _regions.Add(descriptor);
        _occupiedCount = nextOccupiedCount;
        PublishSnapshot();
    }

    public void AddRepeated(
        MicroVoxelRegionBounds bounds,
        int patternOriginX,
        int patternOriginY,
        int patternOriginZ,
        ReadOnlySpan<ulong> occupancy,
        ReadOnlySpan<ushort> materials)
    {
        bounds.Validate();
        EnsureNoOverlap(bounds);
        var descriptor = MicroVoxelRegionDescriptor.Repeated(
            bounds, patternOriginX, patternOriginY, patternOriginZ, occupancy, materials);
        long count = descriptor.CountOccupied(bounds);
        if (count == 0) return;
        long nextOccupiedCount = checked(_occupiedCount + count);
        _regions.Add(descriptor);
        _occupiedCount = nextOccupiedCount;
        PublishSnapshot();
    }

    /// <summary>
    /// Splits descriptors around the requested 16³ page and returns only occupied
    /// values inside it. Returns null when no compressed region intersects the page.
    /// </summary>
    public MicroVoxelPageMaterialization? MaterializePage(int pageX, int pageY, int pageZ)
    {
        MicroVoxelRegionBounds pageBounds = GetPageBounds(pageX, pageY, pageZ);
        MicroVoxelRegionDescriptor[] affected = _regions
            .Where(region => region.Bounds.Intersects(pageBounds))
            .ToArray();
        if (affected.Length == 0) return null;

        var occupancy = new ulong[OccupancyWordCount];
        var materials = new ushort[PageCellCount];
        int count = 0;
        long removedOccupied = 0;

        foreach (MicroVoxelRegionDescriptor descriptor in affected)
        {
            if (!descriptor.Bounds.TryIntersect(pageBounds, out MicroVoxelRegionBounds intersection))
                continue;

            removedOccupied = checked(removedOccupied + descriptor.CountOccupied(intersection));
            for (int y = intersection.MinY; ; y++)
            {
                for (int z = intersection.MinZ; ; z++)
                {
                    for (int x = intersection.MinX; ; x++)
                    {
                        if (descriptor.TryGetMaterial(x, y, z, out ushort material))
                        {
                            int localX = (int)((long)x - (long)pageX * PageEdge);
                            int localY = (int)((long)y - (long)pageY * PageEdge);
                            int localZ = (int)((long)z - (long)pageZ * PageEdge);
                            int index = (localY * PageEdge + localZ) * PageEdge + localX;
                            occupancy[index >> 6] |= 1UL << (index & 63);
                            materials[index] = material;
                            count++;
                        }
                        if (x == intersection.MaxX) break;
                    }
                    if (z == intersection.MaxZ) break;
                }
                if (y == intersection.MaxY) break;
            }
        }

        foreach (MicroVoxelRegionDescriptor descriptor in affected)
        {
            _regions.Remove(descriptor);
            if (descriptor.Bounds.TryIntersect(pageBounds, out MicroVoxelRegionBounds intersection))
                AddRemainder(descriptor, intersection);
            else
                _regions.Add(descriptor);
        }

        _occupiedCount = checked(_occupiedCount - removedOccupied);
        if (_occupiedCount < 0)
            throw new InvalidOperationException("Compressed microvoxel occupancy count became negative.");

        if (removedOccupied != count)
            throw new InvalidOperationException(
                $"Compressed region count mismatch while materializing a page. Expected {removedOccupied}, copied {count}.");

        PublishSnapshot();
        return new MicroVoxelPageMaterialization(occupancy, materials, count);
    }

    private static void ValidateNonOverlapping(IReadOnlyList<MicroVoxelRegionDescriptor> descriptors)
    {
        var singlePage = new Dictionary<(int X, int Y, int Z), List<MicroVoxelRegionDescriptor>>();
        var multiPage = new List<MicroVoxelRegionDescriptor>();

        foreach (MicroVoxelRegionDescriptor descriptor in descriptors)
        {
            MicroVoxelRegionBounds bounds = descriptor.Bounds;
            bounds.Validate();
            int minPageX = FloorDiv16(bounds.MinX);
            int minPageY = FloorDiv16(bounds.MinY);
            int minPageZ = FloorDiv16(bounds.MinZ);
            int maxPageX = FloorDiv16(bounds.MaxX);
            int maxPageY = FloorDiv16(bounds.MaxY);
            int maxPageZ = FloorDiv16(bounds.MaxZ);
            if (minPageX == maxPageX && minPageY == maxPageY && minPageZ == maxPageZ)
            {
                var key = (minPageX, minPageY, minPageZ);
                if (!singlePage.TryGetValue(key, out List<MicroVoxelRegionDescriptor>? bucket))
                    singlePage.Add(key, bucket = new List<MicroVoxelRegionDescriptor>());
                foreach (MicroVoxelRegionDescriptor existing in bucket)
                    if (existing.Bounds.Intersects(bounds))
                        throw new ArgumentException("Compressed microvoxel regions cannot overlap.", nameof(descriptors));
                bucket.Add(descriptor);
            }
            else
            {
                multiPage.Add(descriptor);
            }
        }

        // Wider cuboids are usually generation-wide uniform/repeated regions and
        // therefore few in number. Check them as a separate set, then against the
        // page buckets without expanding any descriptor into per-page entries.
        for (int i = 0; i < multiPage.Count; i++)
        {
            MicroVoxelRegionBounds bounds = multiPage[i].Bounds;
            for (int j = i + 1; j < multiPage.Count; j++)
                if (bounds.Intersects(multiPage[j].Bounds))
                    throw new ArgumentException("Compressed microvoxel regions cannot overlap.", nameof(descriptors));

            foreach (KeyValuePair<(int X, int Y, int Z), List<MicroVoxelRegionDescriptor>> entry in singlePage)
            {
                if (!bounds.Intersects(GetPageBounds(entry.Key.X, entry.Key.Y, entry.Key.Z)))
                    continue;
                foreach (MicroVoxelRegionDescriptor pageRegion in entry.Value)
                    if (bounds.Intersects(pageRegion.Bounds))
                        throw new ArgumentException("Compressed microvoxel regions cannot overlap.", nameof(descriptors));
            }
        }
    }

    private static int FloorDiv16(int value)
    {
        int quotient = value / PageEdge;
        int remainder = value % PageEdge;
        return remainder < 0 ? quotient - 1 : quotient;
    }

    // Readers on the player simulation and render workers use this immutable
    // publication rather than enumerating the UI-owned mutable region list.
    private void PublishSnapshot() => PublishSnapshot(_regions.ToArray());

    private void PublishSnapshot(MicroVoxelRegionDescriptor[] items)
    {
        // Every change ends here, so the old set and its count are still published.
        Journal?.RecordRegions(_published.Items, _published.Cells);
        Volatile.Write(ref _published, new RegionSnapshot(items, _occupiedCount));
    }

    private void EnsureNoOverlap(MicroVoxelRegionBounds bounds)
    {
        if (_regions.Any(region => region.Bounds.Intersects(bounds)))
            throw new ArgumentException("Compressed microvoxel regions cannot overlap.", nameof(bounds));
    }

    private void AddRemainder(
        MicroVoxelRegionDescriptor descriptor,
        MicroVoxelRegionBounds cut)
    {
        MicroVoxelRegionBounds source = descriptor.Bounds;

        // Six disjoint slabs represent the original region minus the cut page.
        if (source.MinX < cut.MinX)
            Add(new MicroVoxelRegionBounds(
                source.MinX, source.MinY, source.MinZ,
                cut.MinX - 1, source.MaxY, source.MaxZ));

        if (cut.MaxX < source.MaxX)
            Add(new MicroVoxelRegionBounds(
                cut.MaxX + 1, source.MinY, source.MinZ,
                source.MaxX, source.MaxY, source.MaxZ));

        if (source.MinY < cut.MinY)
            Add(new MicroVoxelRegionBounds(
                cut.MinX, source.MinY, source.MinZ,
                cut.MaxX, cut.MinY - 1, source.MaxZ));

        if (cut.MaxY < source.MaxY)
            Add(new MicroVoxelRegionBounds(
                cut.MinX, cut.MaxY + 1, source.MinZ,
                cut.MaxX, source.MaxY, source.MaxZ));

        if (source.MinZ < cut.MinZ)
            Add(new MicroVoxelRegionBounds(
                cut.MinX, cut.MinY, source.MinZ,
                cut.MaxX, cut.MaxY, cut.MinZ - 1));

        if (cut.MaxZ < source.MaxZ)
            Add(new MicroVoxelRegionBounds(
                cut.MinX, cut.MinY, cut.MaxZ + 1,
                cut.MaxX, cut.MaxY, source.MaxZ));

        // A slab of a repeated pattern may hold no cell; an empty region cannot be saved.
        void Add(MicroVoxelRegionBounds slab)
        {
            MicroVoxelRegionDescriptor part = descriptor.WithBounds(slab);
            if (part.CountOccupied(slab) > 0) _regions.Add(part);
        }
    }

    private static MicroVoxelRegionBounds GetPageBounds(int pageX, int pageY, int pageZ)
    {
        const int minimumPage = int.MinValue / PageEdge;
        const int maximumPage = int.MaxValue / PageEdge;
        if (pageX < minimumPage || pageX > maximumPage ||
            pageY < minimumPage || pageY > maximumPage ||
            pageZ < minimumPage || pageZ > maximumPage)
            throw new ArgumentOutOfRangeException(nameof(pageX), "Page coordinates must map to the signed microvoxel coordinate range.");

        long minX = (long)pageX * PageEdge;
        long minY = (long)pageY * PageEdge;
        long minZ = (long)pageZ * PageEdge;
        long maxX = Math.Min(int.MaxValue, minX + PageEdge - 1L);
        long maxY = Math.Min(int.MaxValue, minY + PageEdge - 1L);
        long maxZ = Math.Min(int.MaxValue, minZ + PageEdge - 1L);

        return new MicroVoxelRegionBounds(
            checked((int)minX), checked((int)minY), checked((int)minZ),
            checked((int)maxX), checked((int)maxY), checked((int)maxZ));
    }
}
