namespace VoxelForge.Native;

/// <summary>
/// Tracks the latest admitted or invalidated generation for each asynchronous
/// chunk build. Results may publish only while their captured generation is current.
/// </summary>
internal sealed class ChunkBuildVersionTracker<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, long> _versions = new();

    public long Advance(TKey key)
    {
        long next = _versions.GetValueOrDefault(key) + 1;
        _versions[key] = next;
        return next;
    }

    public bool IsCurrent(TKey key, long version) =>
        version > 0 && _versions.TryGetValue(key, out long current) && current == version;

    public TKey[] GetKeys() => _versions.Keys.ToArray();
}
