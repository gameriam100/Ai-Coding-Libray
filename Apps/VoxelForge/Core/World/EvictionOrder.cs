namespace VoxelForge.Native;

/// <summary>A resident chunk with what eviction judges it by, taken once.</summary>
internal readonly record struct EvictionCandidate((int X, int Y, int Z) Chunk, double Distance, bool Cached);

/// <summary>
/// The order in which chunks are dropped when GPU memory is full: cached ones first, then the
/// farthest, those behind the camera counting as farther. Each chunk is measured once: the
/// UI thread changes the mesh cache while the render thread sorts, and a comparer whose
/// answers change makes the sort throw.
/// </summary>
internal static class EvictionOrder
{
    public static EvictionCandidate Measure((int X, int Y, int Z) chunk, (int X, int Y, int Z) center, StreamingFocus? focus)
    {
        double dx = chunk.X - center.X, dy = chunk.Y - center.Y, dz = chunk.Z - center.Z;
        double distance = dx * dx + dy * dy + dz * dz;
        // A chunk behind counts as half as far again.
        if (focus is not null && StreamingPolicy.Tier(chunk.X, chunk.Y, chunk.Z, focus) == 2) distance *= 2.25;
        bool cached = focus?.IsCached?.Invoke(chunk) == true;
        return new EvictionCandidate(chunk, cached ? distance + 1e12 : distance, cached);
    }

    public static List<EvictionCandidate> FarthestFirst(IReadOnlyCollection<(int X, int Y, int Z)> chunks,
        (int X, int Y, int Z) center, StreamingFocus? focus)
    {
        var order = new List<EvictionCandidate>(chunks.Count);
        foreach ((int X, int Y, int Z) chunk in chunks) order.Add(Measure(chunk, center, focus));
        order.Sort(static (a, b) => b.Distance.CompareTo(a.Distance));
        return order;
    }
}
