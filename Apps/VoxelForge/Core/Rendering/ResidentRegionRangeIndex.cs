namespace VoxelForge.Native;

/// <summary>
/// Maintains sorted region ranges as chunk entries are inserted into or removed
/// from a separately sorted resident-chunk list.
/// </summary>
internal static class ResidentRegionRangeIndex
{
    public static void InsertChunk<TKey, TEntry>(
        List<TEntry> ranges,
        TKey region,
        int chunkIndex,
        TEntry newEntry,
        Comparison<TKey> compare,
        Func<TEntry, TKey> getRegion,
        Func<TEntry, int> getFirstChunkIndex,
        Func<TEntry, int> getChunkCount,
        Func<TEntry, int, int, TEntry> withRange)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(ranges);
        ArgumentNullException.ThrowIfNull(compare);
        ArgumentNullException.ThrowIfNull(getRegion);
        ArgumentNullException.ThrowIfNull(getFirstChunkIndex);
        ArgumentNullException.ThrowIfNull(getChunkCount);
        ArgumentNullException.ThrowIfNull(withRange);

        int low = FindInsertionIndex(ranges, region, compare, getRegion);
        if (low < ranges.Count && compare(getRegion(ranges[low]), region) == 0)
        {
            TEntry existing = ranges[low];
            ranges[low] = withRange(existing,
                getFirstChunkIndex(existing),
                checked(getChunkCount(existing) + 1));
        }
        else
        {
            ranges.Insert(low, newEntry);
        }

        // The inserted resident chunk shifts the first index of every later
        // region by one. The current region keeps its original start when the
        // insertion is inside it, or receives chunkIndex when newly created.
        for (int i = low + 1; i < ranges.Count; i++)
        {
            TEntry following = ranges[i];
            ranges[i] = withRange(following,
                checked(getFirstChunkIndex(following) + 1),
                getChunkCount(following));
        }
    }

    public static bool RemoveChunk<TKey, TEntry>(
        List<TEntry> ranges,
        TKey region,
        Comparison<TKey> compare,
        Func<TEntry, TKey> getRegion,
        Func<TEntry, int> getFirstChunkIndex,
        Func<TEntry, int> getChunkCount,
        Func<TEntry, int, int, TEntry> withRange)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(ranges);
        ArgumentNullException.ThrowIfNull(compare);
        ArgumentNullException.ThrowIfNull(getRegion);
        ArgumentNullException.ThrowIfNull(getFirstChunkIndex);
        ArgumentNullException.ThrowIfNull(getChunkCount);
        ArgumentNullException.ThrowIfNull(withRange);

        int low = FindInsertionIndex(ranges, region, compare, getRegion);
        if (low >= ranges.Count || compare(getRegion(ranges[low]), region) != 0)
            return false;

        TEntry existing = ranges[low];
        int count = getChunkCount(existing);
        if (count <= 0)
            throw new InvalidOperationException("A resident region range must contain at least one chunk.");

        int firstFollowingRange;
        if (count == 1)
        {
            ranges.RemoveAt(low);
            // The next region now occupies the deleted range's index.
            firstFollowingRange = low;
        }
        else
        {
            ranges[low] = withRange(existing, getFirstChunkIndex(existing), count - 1);
            firstFollowingRange = low + 1;
        }

        // Removing any resident chunk shifts all following regions back by one.
        // When its region disappears, include the new entry at the deleted slot.
        for (int i = firstFollowingRange; i < ranges.Count; i++)
        {
            TEntry following = ranges[i];
            ranges[i] = withRange(following,
                checked(getFirstChunkIndex(following) - 1),
                getChunkCount(following));
        }
        return true;
    }

    private static int FindInsertionIndex<TKey, TEntry>(
        List<TEntry> ranges,
        TKey region,
        Comparison<TKey> compare,
        Func<TEntry, TKey> getRegion)
    {
        int low = 0, high = ranges.Count;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (compare(getRegion(ranges[middle]), region) < 0)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}
