namespace VoxelForge.Native;

/// <summary>A resident chunk with what eviction judges it by, taken once.</summary>
internal readonly record struct EvictionCandidate((int X, int Y, int Z) Chunk, double Distance, bool Cached);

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
}

/// <summary>What ran out when an upload did not fit. Ray is the ray cells.</summary>
internal enum GpuShortage { Vertices, Light, Ray, Shapes, Materials }

/// <summary>
/// The slots of one GPU texture pool. It grows by whole layers, out of what the budget has
/// left: free bytes in the vertex buffer are of no use to it.
/// </summary>
internal readonly record struct SlotUse(int Used, int Free, int PerLayer, long LayerBytes, int SpareLayers);

/// <summary>
/// The slot pools a resident chunk can take from. Only chunks built in full take ray slots;
/// FullChunks is how many resident ones are.
/// </summary>
internal readonly record struct GpuSlots(SlotUse Light, SlotUse Cells, SlotUse Shapes, SlotUse Materials,
    int FullChunks);

/// <summary>
/// What can be given up for GPU memory: a cached chunk, or a whole 32^3 region (Key is then
/// its region coordinates). Radius is the smallest view radius that still shows any of it,
/// Far that it is drawn (or waits to be drawn) as a far mesh.
/// </summary>
internal readonly record struct RoomCandidate((int X, int Y, int Z) Key, bool Region, bool Cached, bool Far,
    double Distance, int Radius);

/// <summary>
/// Which to drop when GPU memory is full, and when the view may grow again. Victims: cached
/// chunks, then far regions as a whole, then regions with full chunks only. Regions go by the
/// ring they are in, outermost first, and within a ring those behind the camera first: the
/// view radius that remains is round, so dropping a nearer one behind would also give up
/// everything farther in front. Each is measured once: the UI thread changes the mesh cache
/// while the render thread sorts.
/// </summary>
internal static class GpuRoom
{
    public static RoomCandidate CachedChunk((int X, int Y, int Z) chunk, (int X, int Y, int Z) center,
        StreamingFocus? focus)
    {
        EvictionCandidate measured = EvictionOrder.Measure(chunk, center, focus);
        return new RoomCandidate(chunk, false, true, false, measured.Distance, Radius(chunk, center));
    }

    /// <param name="chunks">The region's chunks that are not cached; at least one.</param>
    public static RoomCandidate Region((int X, int Y, int Z) region, IEnumerable<(int X, int Y, int Z)> chunks,
        bool far, (int X, int Y, int Z) center, StreamingFocus? focus)
    {
        StreamingFocus? uncached = focus is null ? null : focus with { IsCached = null };
        double distance = double.MaxValue;
        int radius = int.MaxValue;
        foreach ((int X, int Y, int Z) chunk in chunks)
        {
            distance = Math.Min(distance, EvictionOrder.Measure(chunk, center, uncached).Distance);
            radius = Math.Min(radius, Radius(chunk, center));
        }
        return new RoomCandidate(region, true, false, far, distance, radius);
    }

    private static int Radius((int X, int Y, int Z) chunk, (int X, int Y, int Z) center) =>
        RegionLod.ChunkRadius(chunk.X - center.X, chunk.Y - center.Y, chunk.Z - center.Z);

    public static void Sort(List<RoomCandidate> candidates) => candidates.Sort(static (a, b) =>
    {
        int order = b.Cached.CompareTo(a.Cached);
        if (order == 0) order = b.Far.CompareTo(a.Far);
        if (order == 0 && !a.Cached) order = b.Radius.CompareTo(a.Radius);
        return order != 0 ? order : b.Distance.CompareTo(a.Distance);
    });

    /// <summary>
    /// A GPU eviction is allowed only when every chunk affected by the candidate is
    /// wholly outside the configured active render distance. DrawnDistance is deliberately
    /// not used here: adaptive frame pacing may shorten the current draw distance, but it
    /// must not make chunks inside the user's active view eligible for eviction.
    /// Missing focus data fails closed so an uninitialized/stale camera cannot evict
    /// potentially visible content.
    /// </summary>
    public static bool CanEvict(in RoomCandidate candidate, StreamingFocus? focus)
    {
        if (focus is null || !double.IsFinite(focus.ActiveRenderBlocks) ||
            focus.ActiveRenderBlocks <= 0 || focus.ActiveVerticalChunks < 0)
            return false;

        int count = candidate.Region ? 8 : 1;
        for (int i = 0; i < count; i++)
        {
            var chunk = candidate.Region
                ? (candidate.Key.X * 2 + (i & 1),
                   candidate.Key.Y * 2 + ((i >> 1) & 1),
                   candidate.Key.Z * 2 + (i >> 2))
                : candidate.Key;
            if (StreamingPolicy.IsWithinActiveRenderDistance(
                chunk.Item1, chunk.Item2, chunk.Item3,
                focus.X, focus.Y, focus.Z, focus.ActiveRenderBlocks,
                focus.ActiveVerticalChunks))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The next one to drop for <paramref name="incoming"/>; false when nothing farther is
    /// left, and the incoming one has to go. A region counts as farther only when a view
    /// radius that drops it still keeps the incoming one.
    /// </summary>
    /// <param name="frees">True when dropping it gives back what ran out.</param>
    public static bool TryNext(IReadOnlyList<RoomCandidate> sorted, ref int cursor, in RoomCandidate incoming,
        Func<RoomCandidate, bool> frees, out RoomCandidate victim)
    {
        while (cursor < sorted.Count)
        {
            victim = sorted[cursor++];
            if (victim.Region == incoming.Region && victim.Key == incoming.Key) continue;
            bool farther = victim.Cached
                ? !incoming.Cached || victim.Distance > incoming.Distance
                : !incoming.Cached && victim.Radius > incoming.Radius;
            if (farther && frees(victim)) return true;
        }
        victim = default;
        return false;
    }

    /// <summary>The view radius left once a region that was in view is gone.</summary>
    public static int CapAfter(in RoomCandidate dropped) =>
        Math.Max(StreamingPolicy.MinimumRadius, dropped.Radius - 1);

    /// <summary>Bytes a further upload can use: what the budget has left and what lies free in the vertex buffer.</summary>
    public static long FreeBytes(long limit, long tracked, long vertexCapacity, long vertexUsed) =>
        Math.Max(0, limit - tracked) + Math.Max(0, vertexCapacity - vertexUsed);

    /// <summary>
    /// What <paramref name="chunks"/> more chunks would take, from the vertex bytes of what is
    /// loaded now (chunk meshes and far meshes) per resident chunk.
    /// </summary>
    public static long RingBytes(long chunks, long vertexUsed, int residentChunks, long fallback) =>
        chunks * (residentChunks > 0 ? Math.Max(1, vertexUsed / residentChunks) : fallback);

    /// <summary>
    /// True when every pool has room for the slots <paramref name="chunks"/> more chunks would
    /// take, with a tenth to spare, at the share the resident chunks take now. Ray pools count
    /// only the <paramref name="fullChunks"/> of them that are built in full, far-only ones carry
    /// no ray data. After a ring that did not hold, the pool that ran out (<paramref name="shortage"/>)
    /// must have room for a slot in every one that can take it: the ring is not built yet, and may
    /// need more than the rest.
    /// </summary>
    public static bool SlotsFit(long chunks, long fullChunks, int residentChunks, in GpuSlots slots,
        long budgetLeft, GpuShortage shortage, bool failed)
    {
        int residentFull = slots.FullChunks;
        bool Fits(in SlotUse pool, GpuShortage kind, long chunks, int residentChunks)
        {
            if (pool.Used == 0 || chunks == 0) return true;
            int resident = Math.Max(1, residentChunks);
            long need = (chunks * pool.Used + resident - 1) / resident;
            if (failed && shortage == kind) need = Math.Max(need, chunks);
            need += need / 10;
            long layers = pool.LayerBytes > 0
                ? Math.Clamp(budgetLeft / pool.LayerBytes, 0, pool.SpareLayers)
                : 0;
            return need <= pool.Free + layers * pool.PerLayer;
        }
        return Fits(slots.Light, GpuShortage.Light, chunks, residentChunks) &&
            Fits(slots.Cells, GpuShortage.Ray, fullChunks, residentFull) &&
            Fits(slots.Shapes, GpuShortage.Shapes, fullChunks, residentFull) &&
            Fits(slots.Materials, GpuShortage.Materials, fullChunks, residentFull);
    }

    /// <summary>
    /// One ring back once it fits beside what is loaded with a tenth of the budget to spare;
    /// <paramref name="distance"/> waits longer after a ring that did not hold.
    /// </summary>
    public static bool StepGrowth(StreamingDistance distance, double seconds, int requested, long limit, long free,
        Func<int, long> nextRingBytes, Func<int, bool>? slotsFit = null) =>
        // A ring without slots counts as one as large as the whole budget.
        distance.Step(seconds, requested, false, limit - free, limit,
            radius => slotsFit is null || slotsFit(radius) ? nextRingBytes(radius) : limit);
}
