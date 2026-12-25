namespace VoxelForge.Native;

/// <summary>
/// Validates a resident-region range before draw submission. Bounds alone are
/// insufficient: a stale but in-bounds range can still include chunks belonging
/// to a neighboring region after a rapid upload/removal sequence.
/// </summary>
internal static class ResidentRegionRangeRules
{
    public static bool IsValid<TEntry, TRegion>(
        int firstIndex,
        int count,
        IReadOnlyList<TEntry> residentEntries,
        TRegion expectedRegion,
        Func<TEntry, TRegion> getRegion)
    {
        ArgumentNullException.ThrowIfNull(residentEntries);
        ArgumentNullException.ThrowIfNull(getRegion);

        if (firstIndex < 0 || count <= 0 ||
            firstIndex >= residentEntries.Count ||
            count > residentEntries.Count - firstIndex)
            return false;

        EqualityComparer<TRegion> comparer = EqualityComparer<TRegion>.Default;
        int endExclusive = firstIndex + count;
        for (int i = firstIndex; i < endExclusive; i++)
        {
            if (!comparer.Equals(getRegion(residentEntries[i]), expectedRegion))
                return false;
        }

        return true;
    }
}
