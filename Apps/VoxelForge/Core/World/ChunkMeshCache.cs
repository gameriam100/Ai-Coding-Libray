namespace VoxelForge.Native;

/// <summary>
/// Chunks that left the view but keep their meshes, so walking back is instant. The one that
/// left first goes first. Locked: the renderer asks <see cref="Contains"/> from its thread.
/// </summary>
internal sealed class ChunkMeshCache<TKey> where TKey : notnull
{
    /// <summary>Also bounds what the renderer has to walk through every frame.</summary>
    public const int MaximumChunks = 4096;

    private readonly object _sync = new();
    private readonly LinkedList<(TKey Key, long Bytes)> _order = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, long Bytes)>> _nodes = new();
    private long _bytes;

    public long Bytes { get { lock (_sync) return _bytes; } }
    public int Count { get { lock (_sync) return _nodes.Count; } }
    public bool Contains(TKey key) { lock (_sync) return _nodes.ContainsKey(key); }
    public TKey[] Keys() { lock (_sync) return _nodes.Keys.ToArray(); }

    public void Add(TKey key, long bytes)
    {
        lock (_sync)
        {
            RemoveLocked(key);
            _nodes[key] = _order.AddLast((key, bytes));
            _bytes += bytes;
        }
    }

    /// <summary>The chunk is wanted again or its mesh is gone.</summary>
    public bool Remove(TKey key) { lock (_sync) return RemoveLocked(key); }

    /// <summary>Takes out the oldest chunk while the cache holds more than the budget.</summary>
    public bool TryTakeOldest(long budget, out TKey key)
    {
        lock (_sync)
        {
            if (_order.First is { } first && (_bytes > budget || _nodes.Count > MaximumChunks))
            {
                key = first.Value.Key;
                RemoveLocked(key);
                return true;
            }
            key = default!;
            return false;
        }
    }

    private bool RemoveLocked(TKey key)
    {
        if (!_nodes.Remove(key, out var node)) return false;
        _order.Remove(node);
        _bytes -= node.Value.Bytes;
        return true;
    }
}

internal static class ChunkCacheBudget
{
    /// <summary>
    /// What cached chunks may hold: a quarter of the RAM setting and of the GPU limit, and
    /// only what the wanted chunks leave free. Nothing while memory or the GPU limits the view.
    /// </summary>
    /// <param name="wanted">Bytes of loaded and about to be loaded chunks that are not cached.</param>
    /// <param name="cached">Bytes cached now: a nearly full GPU lets the cache turn over, not grow.</param>
    public static long Bytes(long memoryLimit, long gpuLimit, long gpuBytes, long wanted, long cached, bool restricted)
    {
        if (restricted) return 0;
        long share = Math.Min(memoryLimit, gpuLimit) / 4;
        if (gpuBytes > gpuLimit / 10 * 9) share = Math.Min(share, cached);
        return Math.Clamp(memoryLimit - wanted, 0, share);
    }
}

/// <summary>
/// Loading leaves the managed heap far larger than what lives in it. Compacting it is worth
/// one short pause while nothing happens; a big heap would make that pause long.
/// </summary>
internal static class HeapTrim
{
    private const long Mb = 1024L * 1024L;
    private const long SlackBytes = 128 * Mb, LiveLimitBytes = 384 * Mb;

    public static bool IsWorthIt(long committedBytes, long liveBytes) =>
        liveBytes <= LiveLimitBytes && committedBytes - liveBytes >= SlackBytes;
}
