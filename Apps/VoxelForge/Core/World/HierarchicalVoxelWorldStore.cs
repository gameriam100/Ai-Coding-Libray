namespace VoxelForge.Native;

/// <summary>
/// One canonical mutation expressed in either world-block coordinates or
/// 1/16-block microvoxel coordinates. Material zero represents empty space.
/// </summary>
internal readonly record struct HierarchicalVoxelMutation(
    VoxelResolution Resolution,
    int X,
    int Y,
    int Z,
    ushort MaterialId);

internal readonly record struct HierarchicalVoxelWorldRegionSnapshot(
    VoxelResolution Resolution,
    HierarchicalVoxelChunkSnapshot Snapshot);

/// <summary>
/// Sparse, lazy world index over the Step 1 hierarchical region representation.
/// Existing RLE and compressed microvoxel stores remain the persistence/backing
/// adapters while each 64³ region is hydrated only when first read or edited.
/// Subsequent mutations update the materialized hierarchy incrementally.
/// </summary>
internal sealed class HierarchicalVoxelWorldStore
{
    private readonly object _sync = new();
    private const int EmptyRegionCacheCapacity = 4096;
    private readonly Dictionary<(VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk), HierarchicalVoxelChunk> _chunks = new();
    private readonly HashSet<(VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk)> _emptyRegions = new();
    private readonly Action<VoxelResolution, HierarchicalVoxelChunkKey, HierarchicalVoxelChunk> _hydrateRegion;
    private long _revision;

    public HierarchicalVoxelWorldStore(
        Action<VoxelResolution, HierarchicalVoxelChunkKey, HierarchicalVoxelChunk> hydrateRegion)
    {
        _hydrateRegion = hydrateRegion ?? throw new ArgumentNullException(nameof(hydrateRegion));
    }

    public long Revision
    {
        get { lock (_sync) return _revision; }
    }

    public int MaterializedRegionCount
    {
        get { lock (_sync) return _chunks.Count; }
    }

    public int CachedEmptyRegionCount
    {
        get { lock (_sync) return _emptyRegions.Count; }
    }

    /// <summary>
    /// Applies a batch with last-write-wins semantics per coordinate. Updates are
    /// coalesced by 64³ region and local voxel index before any region is touched.
    /// </summary>
    public int ApplyBatch(IEnumerable<HierarchicalVoxelMutation> mutations, Action? applyBackingMutation = null)
    {
        ArgumentNullException.ThrowIfNull(mutations);

        var grouped = new Dictionary<
            (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk),
            Dictionary<int, ushort>>();

        foreach (HierarchicalVoxelMutation mutation in mutations)
        {
            ValidateResolution(mutation.Resolution);
            HierarchicalVoxelAddress address =
                HierarchicalVoxelChunkKey.FromWorld(mutation.X, mutation.Y, mutation.Z);
            var key = (mutation.Resolution, address.Chunk);
            if (!grouped.TryGetValue(key, out Dictionary<int, ushort>? updates))
                grouped.Add(key, updates = new Dictionary<int, ushort>());

            int localIndex = address.LocalX +
                HierarchicalVoxelChunk.Edge * (address.LocalZ +
                HierarchicalVoxelChunk.Edge * address.LocalY);
            updates[localIndex] = mutation.MaterialId;
        }

        if (grouped.Count == 0)
            return 0;

        int changedCount = 0;
        lock (_sync)
        {
            // Hydrate every target region from the compatibility backends before
            // the backing write. The callback then commits the legacy mirror, after
            // which the hierarchy receives the same coalesced mutation batch.
            var targetChunks = new Dictionary<
                (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk),
                HierarchicalVoxelChunk>();
            foreach (var key in grouped.Keys)
                targetChunks.Add(key, GetOrCreateRegionLocked(key));

            applyBackingMutation?.Invoke();

            foreach (KeyValuePair<
                (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk),
                Dictionary<int, ushort>> region in grouped)
            {
                HierarchicalVoxelChunk chunk = targetChunks[region.Key];
                foreach (KeyValuePair<int, ushort> update in region.Value.OrderBy(pair => pair.Key))
                {
                    int index = update.Key;
                    int x = index & HierarchicalVoxelChunkKey.Mask;
                    int z = (index >> HierarchicalVoxelChunkKey.Shift) & HierarchicalVoxelChunkKey.Mask;
                    int y = index >> (HierarchicalVoxelChunkKey.Shift * 2);
                    if (chunk.SetVoxel(x, y, z, update.Value))
                        changedCount++;
                }
            }

            // A no-op removal from a freshly hydrated empty region should
            // not leave a full set of empty occupancy arrays resident.
            // Keep recently edited empty regions until their dirty snapshot is consumed.
            foreach (KeyValuePair<
                (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk),
                HierarchicalVoxelChunk> entry in targetChunks)
            {
                if (!entry.Value.IsEmpty || entry.Value.Revision != 0)
                    continue;
                _chunks.Remove(entry.Key);
                RememberEmptyRegionLocked(entry.Key);
            }

            if (changedCount != 0)
                _revision = checked(_revision + 1);
        }

        return changedCount;
    }

    public bool SetVoxel(
        VoxelResolution resolution, int x, int y, int z, ushort materialId,
        Action? applyBackingMutation = null) =>
        ApplyBatch([new HierarchicalVoxelMutation(resolution, x, y, z, materialId)],
            applyBackingMutation) != 0;

    public bool TryGetMaterial(
        VoxelResolution resolution, int x, int y, int z, out ushort materialId)
    {
        ValidateResolution(resolution);
        HierarchicalVoxelAddress address =
            HierarchicalVoxelChunkKey.FromWorld(x, y, z);
        lock (_sync)
        {
            HierarchicalVoxelChunk? chunk =
                GetOrHydrateRegionForReadLocked((resolution, address.Chunk));
            if (chunk is null)
            {
                materialId = 0;
                return false;
            }

            materialId = chunk.GetMaterialId(address.LocalX, address.LocalY, address.LocalZ);
            return materialId != 0;
        }
    }

    public bool IsOccupied(VoxelResolution resolution, int x, int y, int z) =>
        TryGetMaterial(resolution, x, y, z, out _);

    /// <summary>
    /// Checks a sparse set of indexed voxel candidates against canonical
    /// occupancy. Unlike a render-chunk AABB query, this hydrates only regions
    /// that actually contain candidates and stops at the first occupied cell.
    /// Call on the owning/editor thread because a candidate may hydrate a region.
    /// </summary>
    public bool IntersectsOccupiedCells(
        VoxelResolution resolution,
        IEnumerable<(int X, int Y, int Z)> candidates)
    {
        ValidateResolution(resolution);
        ArgumentNullException.ThrowIfNull(candidates);

        lock (_sync)
        {
            foreach ((int x, int y, int z) in candidates)
            {
                HierarchicalVoxelAddress address =
                    HierarchicalVoxelChunkKey.FromWorld(x, y, z);
                HierarchicalVoxelChunk? chunk =
                    GetOrHydrateRegionForReadLocked((resolution, address.Chunk));
                if (chunk is not null && chunk.IsVoxelOccupied(
                    address.LocalX, address.LocalY, address.LocalZ))
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Tests an inclusive world-space box against the canonical occupancy
    /// hierarchy. The query visits only intersected 64³ regions and lets each
    /// region skip empty 8³ and 2³ parents before fine voxel reads.
    /// </summary>
    public bool IntersectsOccupiedBox(
        VoxelResolution resolution,
        int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ)
    {
        ValidateResolution(resolution);
        if (minX > maxX || minY > maxY || minZ > maxZ)
            throw new ArgumentException("World occupancy bounds must be ordered.");

        HierarchicalVoxelChunkKey first = HierarchicalVoxelChunkKey.FromWorld(minX, minY, minZ).Chunk;
        HierarchicalVoxelChunkKey last = HierarchicalVoxelChunkKey.FromWorld(maxX, maxY, maxZ).Chunk;
        lock (_sync)
        {
            for (long chunkY = first.Y; chunkY <= last.Y; chunkY++)
            for (long chunkZ = first.Z; chunkZ <= last.Z; chunkZ++)
            for (long chunkX = first.X; chunkX <= last.X; chunkX++)
            {
                var key = new HierarchicalVoxelChunkKey((int)chunkX, (int)chunkY, (int)chunkZ);
                long originX = key.WorldOriginX;
                long originY = key.WorldOriginY;
                long originZ = key.WorldOriginZ;
                int localMinX = (int)Math.Max(0L, (long)minX - originX);
                int localMinY = (int)Math.Max(0L, (long)minY - originY);
                int localMinZ = (int)Math.Max(0L, (long)minZ - originZ);
                int localMaxX = (int)Math.Min(HierarchicalVoxelChunk.Edge - 1L, (long)maxX - originX);
                int localMaxY = (int)Math.Min(HierarchicalVoxelChunk.Edge - 1L, (long)maxY - originY);
                int localMaxZ = (int)Math.Min(HierarchicalVoxelChunk.Edge - 1L, (long)maxZ - originZ);
                if (localMinX > localMaxX || localMinY > localMaxY || localMinZ > localMaxZ)
                    continue;

                HierarchicalVoxelChunk? chunk =
                    GetOrHydrateRegionForReadLocked((resolution, key));
                if (chunk is not null && chunk.IntersectsOccupiedBox(
                    localMinX, localMinY, localMinZ,
                    localMaxX, localMaxY, localMaxZ))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads the hierarchical empty-space step and fine material in one store
    /// operation. The first query for a region hydrates it through the backing
    /// adapter; callers must use this on the owning/editor thread.
    /// </summary>
    public int GetTraversalStepSize(
        VoxelResolution resolution, int x, int y, int z, out ushort materialId)
    {
        ValidateResolution(resolution);
        HierarchicalVoxelAddress address = HierarchicalVoxelChunkKey.FromWorld(x, y, z);
        lock (_sync)
        {
            HierarchicalVoxelChunk? chunk =
                GetOrHydrateRegionForReadLocked((resolution, address.Chunk));
            if (chunk is null)
            {
                materialId = 0;
                return HierarchicalVoxelChunk.Edge;
            }

            return chunk.GetTraversalStepSize(
                address.LocalX, address.LocalY, address.LocalZ, out materialId);
        }
    }

    /// <summary>
    /// Captures and consumes only regions with pending edits. Each snapshot owns
    /// copies of its occupancy and material data and can safely cross worker threads.
    /// </summary>
    public IReadOnlyList<HierarchicalVoxelWorldRegionSnapshot> CaptureDirtySnapshots()
    {
        lock (_sync)
        {
            var snapshots = new List<HierarchicalVoxelWorldRegionSnapshot>();
            var emptyKeys = new List<(VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk)>();
            foreach (KeyValuePair<
                (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk),
                HierarchicalVoxelChunk> entry in _chunks
                .OrderBy(pair => pair.Key.Resolution)
                .ThenBy(pair => pair.Key.Chunk.X)
                .ThenBy(pair => pair.Key.Chunk.Y)
                .ThenBy(pair => pair.Key.Chunk.Z))
            {
                HierarchicalVoxelChunkSnapshot snapshot =
                    entry.Value.CaptureSnapshotAndClearDirtyBounds();
                if (snapshot.DirtyBounds is not null)
                    snapshots.Add(new HierarchicalVoxelWorldRegionSnapshot(
                        entry.Key.Resolution, snapshot));
                if (entry.Value.IsEmpty)
                    emptyKeys.Add(entry.Key);
            }

            // Empty regions are no longer needed after their removal snapshot has
            // been published. A small negative cache prevents repeated rehydration.
            foreach (var key in emptyKeys)
            {
                _chunks.Remove(key);
                RememberEmptyRegionLocked(key);
            }

            return snapshots;
        }
    }

    /// <summary>
    /// Drops cached regions for one coordinate resolution. The next query/edit
    /// hydrates them again from that resolution's current compatibility backend.
    /// Use after descriptor replacement or world restore.
    /// </summary>
    public void Invalidate(VoxelResolution resolution)
    {
        ValidateResolution(resolution);
        lock (_sync)
        {
            int removed = 0;
            foreach (var key in _chunks.Keys.Where(key => key.Resolution == resolution).ToArray())
                if (_chunks.Remove(key))
                    removed++;
            int emptyRemoved = _emptyRegions.RemoveWhere(key => key.Resolution == resolution);
            if (removed != 0 || emptyRemoved != 0)
                _revision = checked(_revision + 1);
        }
    }

    /// <summary>Drops the cached 64³ regions that hold the given cells of one resolution.</summary>
    public void InvalidateRegions(VoxelResolution resolution, IEnumerable<HierarchicalVoxelChunkKey> regions)
    {
        ValidateResolution(resolution);
        lock (_sync)
        {
            bool removed = false;
            foreach (HierarchicalVoxelChunkKey region in regions)
                removed |= _chunks.Remove((resolution, region)) | _emptyRegions.Remove((resolution, region));
            if (removed) _revision = checked(_revision + 1);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            if (_chunks.Count == 0 && _emptyRegions.Count == 0)
                return;
            _chunks.Clear();
            _emptyRegions.Clear();
            _revision = checked(_revision + 1);
        }
    }

    private HierarchicalVoxelChunk GetOrCreateRegionLocked(
        (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk) key)
    {
        if (_chunks.TryGetValue(key, out HierarchicalVoxelChunk? existing))
            return existing;

        _emptyRegions.Remove(key);
        var created = new HierarchicalVoxelChunk(key.Chunk);
        _chunks.Add(key, created);
        try
        {
            _hydrateRegion(key.Resolution, key.Chunk, created);
            created.ResetTrackingAfterHydration();
            return created;
        }
        catch
        {
            _chunks.Remove(key);
            throw;
        }
    }

    private HierarchicalVoxelChunk? GetOrHydrateRegionForReadLocked(
        (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk) key)
    {
        if (_chunks.TryGetValue(key, out HierarchicalVoxelChunk? existing))
            return existing;
        if (_emptyRegions.Contains(key))
            return null;

        var created = new HierarchicalVoxelChunk(key.Chunk);
        _hydrateRegion(key.Resolution, key.Chunk, created);
        created.ResetTrackingAfterHydration();
        if (created.IsEmpty)
        {
            RememberEmptyRegionLocked(key);
            return null;
        }

        _chunks.Add(key, created);
        return created;
    }

    private void RememberEmptyRegionLocked(
        (VoxelResolution Resolution, HierarchicalVoxelChunkKey Chunk) key)
    {
        if (_emptyRegions.Contains(key))
            return;

        // Negative read caching is bounded so a long camera traversal through
        // empty space cannot grow the sparse world index without limit.
        if (_emptyRegions.Count >= EmptyRegionCacheCapacity)
        {
            using var iterator = _emptyRegions.GetEnumerator();
            if (iterator.MoveNext())
                _emptyRegions.Remove(iterator.Current);
        }

        _emptyRegions.Add(key);
    }

    private static void ValidateResolution(VoxelResolution resolution)
    {
        if (resolution is not VoxelResolution.WholeBlock and not VoxelResolution.MicroVoxel)
            throw new ArgumentOutOfRangeException(nameof(resolution), resolution,
                "Only whole-block and microvoxel coordinate layers are supported.");
    }
}
