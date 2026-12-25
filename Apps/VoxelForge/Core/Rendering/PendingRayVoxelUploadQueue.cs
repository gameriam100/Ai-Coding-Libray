namespace VoxelForge.Native;

/// <summary>
/// Latest-value queue for chunk-owned GPU payloads that can be retried
/// independently of the chunk's primary mesh upload.
/// Callers synchronize access with their existing command lock.
/// </summary>
internal sealed class PendingRayVoxelUploadQueue<TPayload>
{
    private readonly Dictionary<(int X, int Y, int Z), TPayload> _pending = new();

    public int Count => _pending.Count;

    public long GetTotalBytes(Func<TPayload, long> getByteSize)
    {
        ArgumentNullException.ThrowIfNull(getByteSize);
        long total = 0;
        foreach (TPayload payload in _pending.Values)
        {
            long bytes = getByteSize(payload);
            if (bytes < 0)
                throw new InvalidOperationException("Pending GPU payload sizes cannot be negative.");
            total = checked(total + bytes);
        }
        return total;
    }

    public void SetLatest((int X, int Y, int Z) key, TPayload payload) =>
        _pending[key] = payload;

    public bool Remove((int X, int Y, int Z) key) => _pending.Remove(key);

    public void Clear() => _pending.Clear();

    public int DrainTo(
        KeyValuePair<(int X, int Y, int Z), TPayload>[] destination,
        int maximumCount,
        long byteBudget,
        Func<TPayload, long> getByteSize,
        bool allowSingleOversizedFallback,
        out long selectedBytes)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(getByteSize);
        selectedBytes = 0;
        int limit = Math.Min(Math.Max(0, maximumCount), destination.Length);
        if (limit == 0 || _pending.Count == 0)
            return 0;

        long budget = Math.Max(0, byteBudget);
        KeyValuePair<(int X, int Y, int Z), TPayload> oversized = default;
        long oversizedBytes = 0;
        bool hasOversized = false;
        int selected = 0;

        foreach (KeyValuePair<(int X, int Y, int Z), TPayload> item in _pending)
        {
            if (selected >= limit) break;
            long itemBytes = getByteSize(item.Value);
            if (itemBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(getByteSize),
                    "Pending GPU payload sizes cannot be negative.");

            if (itemBytes > budget - selectedBytes)
            {
                if (!hasOversized)
                {
                    oversized = item;
                    oversizedBytes = itemBytes;
                    hasOversized = true;
                }
                continue;
            }

            destination[selected++] = item;
            selectedBytes += itemBytes;
        }

        if (selected == 0 && hasOversized && allowSingleOversizedFallback)
        {
            destination[selected++] = oversized;
            selectedBytes = oversizedBytes;
        }

        for (int i = 0; i < selected; i++)
            _pending.Remove(destination[i].Key);

        return selected;
    }
}
