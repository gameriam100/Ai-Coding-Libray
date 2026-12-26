namespace VoxelForge.Native;

/// <summary>
/// One place for the size limits of a world. Editing stops at the Max values; loading
/// accepts far more, so a world that grew past them (older builds, hand placing) opens.
/// </summary>
internal static class WorldLimits
{
    public const int MaxBlocks = 4_000_000;
    public const int MaxLoadBlocks = 16_000_000;
    /// <summary>Microvoxels kept one by one; full pages are stored compressed instead.</summary>
    public const int MaxSingleMicro = 500_000;
    public const int MaxLoadSingleMicro = 4_000_000;
    /// <summary>Compressed pattern pages, about 9 KB each in a save (limit 1 GB).</summary>
    public const int MaxPatternRegions = 100_000;
    /// <summary>A 16x16x16 page with this many microvoxels is smaller as one pattern.</summary>
    public const int CompactPageCells = 64;
    /// <summary>Glowing blocks; each is about 120 bytes of the 64 MB project metadata.</summary>
    public const int MaxLights = 200_000;

    public static bool Fits(long current, long added, long removed, long limit) =>
        added <= removed || current + added - removed <= limit;

    /// <summary>Keeps a clip of this size inside the world. False when it cannot fit.</summary>
    public static bool TryClampOrigin(Cell origin, int sizeX, int sizeY, int sizeZ, EditWorld world,
        out Cell clamped)
    {
        long lowest = world.MinHorizontal, span = world.MaxHorizontal - lowest + 1;
        clamped = origin;
        if (sizeY > world.Height || sizeX > span || sizeZ > span) return false;
        clamped = new Cell(
            (int)Math.Clamp(origin.X, lowest, (long)world.MaxHorizontal - sizeX + 1),
            Math.Clamp(origin.Y, 0, world.Height - sizeY),
            (int)Math.Clamp(origin.Z, lowest, (long)world.MaxHorizontal - sizeZ + 1));
        return true;
    }
}
