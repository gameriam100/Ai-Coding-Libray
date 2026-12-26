namespace VoxelForge.Native;

internal enum VolumeGenerationPattern : byte
{
    Solid,
    HollowShell,
    RepeatedCustomShape,
    ProceduralMask
}

/// <summary>
/// Immutable description of a future bulk-volume operation. Dimensions and origins
/// are expressed in microvoxel coordinates, matching the existing world storage.
/// </summary>
internal sealed record VolumeGenerationRequest
{
    public const int MaximumOccupancyEstimateBasisPoints = 10_000;

    public int OriginX { get; }
    public int OriginY { get; }
    public int OriginZ { get; }
    public long Width { get; }
    public long Height { get; }
    public long Depth { get; }
    public VolumeGenerationPattern Pattern { get; }
    public ushort MaterialId { get; }
    public int Seed { get; }
    public int OccupancyEstimateBasisPoints { get; }

    public VolumeGenerationRequest(
        int originX,
        int originY,
        int originZ,
        long width,
        long height,
        long depth,
        VolumeGenerationPattern pattern,
        ushort materialId,
        int seed = 0,
        int occupancyEstimateBasisPoints = MaximumOccupancyEstimateBasisPoints)
    {
        ValidateAxis(originX, width, nameof(width));
        ValidateAxis(originY, height, nameof(height));
        ValidateAxis(originZ, depth, nameof(depth));

        if (!Enum.IsDefined(pattern))
            throw new ArgumentOutOfRangeException(nameof(pattern), "Unknown volume generation pattern.");
        if (materialId == 0)
            throw new ArgumentOutOfRangeException(nameof(materialId), "Material ID zero is reserved for empty voxels.");
        if ((uint)occupancyEstimateBasisPoints > MaximumOccupancyEstimateBasisPoints)
            throw new ArgumentOutOfRangeException(nameof(occupancyEstimateBasisPoints));

        if (pattern == VolumeGenerationPattern.Solid &&
            occupancyEstimateBasisPoints != MaximumOccupancyEstimateBasisPoints)
            throw new ArgumentException("A solid volume must have a 100% occupancy estimate.", nameof(occupancyEstimateBasisPoints));

        OriginX = originX;
        OriginY = originY;
        OriginZ = originZ;
        Width = width;
        Height = height;
        Depth = depth;
        Pattern = pattern;
        MaterialId = materialId;
        Seed = seed;
        OccupancyEstimateBasisPoints = occupancyEstimateBasisPoints;
    }

    private static void ValidateAxis(int origin, long length, string parameterName)
    {
        if (length <= 0)
            throw new ArgumentOutOfRangeException(parameterName, "Volume dimensions must be positive.");

        long lastCoordinate = checked((long)origin + length - 1L);
        if (lastCoordinate > int.MaxValue || lastCoordinate < int.MinValue)
            throw new ArgumentOutOfRangeException(parameterName,
                "The generated volume must fit within the existing signed 32-bit microvoxel coordinate range.");
    }
}

/// <summary>
/// Resource estimate for a request. Page payload sizes count only the two backing
/// arrays currently allocated by MicroVoxelStorage; dictionary entries, page objects,
/// snapshots, undo data, temporary generation buffers, and GPU resources are excluded.
/// </summary>
internal readonly record struct VolumeGenerationEstimate(
    long LogicalPositionCount,
    long EstimatedOccupiedPositionCount,
    long BoundingPageCount,
    long MaximumAllocatedPageCount,
    long MinimumPackedOccupancyBytes,
    long EstimatedPackedMaterialBytes,
    long CurrentPageOccupancyCapacityBytes,
    long CurrentPageMaterialCapacityBytes,
    long CurrentPagePayloadUpperBoundBytes)
{
    public long MinimumPackedPayloadBytes =>
        checked(MinimumPackedOccupancyBytes + EstimatedPackedMaterialBytes);
}

/// <summary>
/// Pure preflight math for bulk microvoxel requests. It never allocates voxel or page
/// buffers, so even very large requests can be inspected safely before generation.
/// </summary>
internal static class VolumeGenerationPreflight
{
    public const int PageEdge = 16;
    public const int PageCellCount = PageEdge * PageEdge * PageEdge;
    public const long OccupancyBytesPerPage = PageCellCount / 8;
    public const long MaterialBytesPerPage = PageCellCount * sizeof(ushort);
    public const long PayloadBytesPerPage = OccupancyBytesPerPage + MaterialBytesPerPage;

    /// <summary>A stored pattern page (about 17 KB) and what saving it takes for a moment.</summary>
    public const long BytesPerRegion = 24 * 1024;
    /// <summary>Left free for the rest of the PC.</summary>
    public const long MemoryReserveBytes = 512L * 1024 * 1024;

    /// <summary>Solid and repeated volumes are one region; the others one per page.</summary>
    public static bool FitsMemory(VolumeGenerationEstimate estimate, VolumeGenerationPattern pattern, long freeBytes)
    {
        long regions = pattern is VolumeGenerationPattern.Solid or VolumeGenerationPattern.RepeatedCustomShape
            ? 1 : Math.Max(1, estimate.MaximumAllocatedPageCount);
        return regions <= (freeBytes - MemoryReserveBytes) / BytesPerRegion;
    }

    public static VolumeGenerationEstimate Estimate(VolumeGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        long logicalPositions = checked(checked(request.Width * request.Height) * request.Depth);
        long occupiedPositions = ScaleCeiling(
            logicalPositions, request.OccupancyEstimateBasisPoints,
            VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints);

        long pagesX = CountPagesAcrossAxis(request.OriginX, request.Width);
        long pagesY = CountPagesAcrossAxis(request.OriginY, request.Height);
        long pagesZ = CountPagesAcrossAxis(request.OriginZ, request.Depth);
        long boundingPages = checked(checked(pagesX * pagesY) * pagesZ);

        // In the worst spatial distribution, every estimated occupied position
        // can touch a different page. Never claim the occupancy percentage predicts
        // a clustered placement pattern.
        long maximumAllocatedPages = Math.Min(boundingPages, occupiedPositions);
        long pageOccupancyBytes = checked(maximumAllocatedPages * OccupancyBytesPerPage);
        long pageMaterialBytes = checked(maximumAllocatedPages * MaterialBytesPerPage);
        long pagePayloadBytes = checked(pageOccupancyBytes + pageMaterialBytes);
        long packedOccupancyBytes = DivideRoundUp(logicalPositions, 8);
        long packedMaterialBytes = checked(occupiedPositions * sizeof(ushort));

        return new VolumeGenerationEstimate(
            logicalPositions,
            occupiedPositions,
            boundingPages,
            maximumAllocatedPages,
            packedOccupancyBytes,
            packedMaterialBytes,
            pageOccupancyBytes,
            pageMaterialBytes,
            pagePayloadBytes);
    }

    private static long CountPagesAcrossAxis(int origin, long length)
    {
        long lastCoordinate = checked((long)origin + length - 1L);
        long firstPage = FloorDivide(origin, PageEdge);
        long lastPage = FloorDivide(lastCoordinate, PageEdge);
        return checked(lastPage - firstPage + 1L);
    }

    private static long FloorDivide(long value, int divisor)
    {
        long quotient = value / divisor;
        long remainder = value % divisor;
        return remainder < 0 ? quotient - 1L : quotient;
    }

    private static long DivideRoundUp(long value, long divisor)
    {
        if (value < 0 || divisor <= 0)
            throw new ArgumentOutOfRangeException(nameof(value));

        return value / divisor + (value % divisor == 0 ? 0 : 1);
    }

    private static long ScaleCeiling(long value, int numerator, int denominator)
    {
        long whole = value / denominator;
        long remainder = value % denominator;
        long scaledWhole = checked(whole * numerator);
        long scaledRemainder = checked(remainder * numerator);
        return checked(scaledWhole + DivideRoundUp(scaledRemainder, denominator));
    }
}
