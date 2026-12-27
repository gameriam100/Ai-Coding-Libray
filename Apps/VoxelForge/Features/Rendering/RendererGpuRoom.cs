using OpenTK.Mathematics;

namespace VoxelForge.Native;

/// <summary>Makes room in GPU memory for a chunk or a far mesh; <see cref="GpuRoom"/> chooses.</summary>
internal sealed partial class VoxelOpenGlRenderer
{
    // Vertex ranges given back so far.
    private long _vertexFrees;

    /// <summary>One upload's search for room. The candidates are listed when first needed.</summary>
    private sealed class RoomSearch
    {
        public readonly (int X, int Y, int Z) Center;
        public readonly StreamingFocus? Focus = StreamingFocus.Current;
        public readonly (int X, int Y, int Z) Region;
        /// <summary>The chunk coming in; null for a far mesh.</summary>
        public readonly (int X, int Y, int Z)? Chunk;
        public RoomCandidate Incoming;
        public List<RoomCandidate>? Candidates;
        public int Cursor;
        public GpuShortage Shortage;
        public bool SpareTried;

        public RoomSearch(Vector3 streamCenter, (int X, int Y, int Z) region, (int X, int Y, int Z)? chunk)
        {
            Center = ((int)MathF.Floor(streamCenter.X / 16f), (int)MathF.Floor(streamCenter.Y / 16f),
                (int)MathF.Floor(streamCenter.Z / 16f));
            (Region, Chunk) = (region, chunk);
        }
    }

    private static (int X, int Y, int Z) RegionOf((int X, int Y, int Z) chunk) =>
        (ChunkRegionMath.FloorDivTwo(chunk.X), ChunkRegionMath.FloorDivTwo(chunk.Y),
            ChunkRegionMath.FloorDivTwo(chunk.Z));

    private static (int X, int Y, int Z) ChunkOf((int X, int Y, int Z) region, int i) =>
        (region.X * 2 + (i & 1), region.Y * 2 + ((i >> 1) & 1), region.Z * 2 + (i >> 2));

    private bool HasFarOnlyChunk(GraphicsRegionKey region)
    {
        for (int i = 0; i < 8; i++)
            if (_chunks.TryGetValue(ChunkOf((region.X, region.Y, region.Z), i), out ChunkGpuMesh? mesh) &&
                mesh.FarOnly) return true;
        return false;
    }

    private long FarMeshBytes((int X, int Y, int Z) region)
    {
        long bytes = 0;
        if (_farRegions.TryGetValue(new GraphicsRegionKey(region.X, region.Y, region.Z), out FarRegion? state))
            for (int level = 1; level <= RegionLod.Levels; level++) bytes += state.At(level).Capacity;
        return bytes;
    }

    /// <summary>Gives up one victim; false when the incoming one has to go.</summary>
    private bool MakeRoom(RoomSearch room, GpuShortage shortage)
    {
        // Meshes kept for a region that is drawn from its chunks cost no view at all.
        if (!room.SpareTried)
        {
            room.SpareTried = true;
            if (shortage == GpuShortage.Vertices && FreeSpareFarMeshes()) return true;
        }
        if (room.Candidates is null) ListCandidates(room);
        if (room.Shortage != shortage) (room.Shortage, room.Cursor) = (shortage, 0);
        // What is beyond the view already costs nothing that is in it.
        if (!room.Incoming.Cached && room.Incoming.Radius > GpuViewCap.Radius) return false;
        if (!GpuRoom.TryNext(room.Candidates!, ref room.Cursor, room.Incoming,
                candidate => Frees(candidate, shortage) && CanEvict(candidate, room.Focus), out RoomCandidate victim))
            return false;
        NoteDropped(victim, shortage);
        string reason = "GPU " + shortage + " pressure; farthest eligible allocation";
        if (victim.Region)
        {
            int chunksBefore = _evictedChunks.Count;
            DropRegion(victim.Key, reason);
            Interlocked.Increment(ref _gpuEvictedRegionCount);
            int removedChunks = _evictedChunks.Count - chunksBefore;
            if (removedChunks > 0) Interlocked.Add(ref _gpuEvictedChunkCount, removedChunks);
        }
        else
        {
            EvictChunk(victim.Key);
            System.Diagnostics.Trace.WriteLine("[VoxelForge GPU eviction] chunk=" + victim.Key + " reason=" + reason);
            _evictedChunks.Add(victim.Key);
            Interlocked.Increment(ref _gpuEvictedChunkCount);
        }
        return true;
    }

    // Dropping a cached chunk costs no view distance.
    private static void NoteDropped(in RoomCandidate dropped, GpuShortage shortage)
    {
        if (dropped.Cached) return;
        GpuViewCap.Shortage = shortage;
        GpuViewCap.Lower(GpuRoom.CapAfter(dropped));
    }

    private void ListCandidates(RoomSearch room)
    {
        var candidates = new List<RoomCandidate>();
        var regions = new Dictionary<(int X, int Y, int Z), (List<(int X, int Y, int Z)> Chunks, bool Far)>();
        void Add((int X, int Y, int Z) chunk, bool far)
        {
            var region = RegionOf(chunk);
            if (!regions.TryGetValue(region, out var entry)) entry = (new(8), FarMeshBytes(region) > 0);
            entry.Chunks.Add(chunk);
            regions[region] = (entry.Chunks, entry.Far || far);
        }
        foreach (var (chunk, mesh) in _chunks)
        {
            if (room.Focus?.IsCached?.Invoke(chunk) == true)
                candidates.Add(GpuRoom.CachedChunk(chunk, room.Center, room.Focus));
            else Add(chunk, mesh.FarOnly);
        }
        bool cached = room.Chunk is { } key && room.Focus?.IsCached?.Invoke(key) == true;
        if (room.Chunk is { } incoming && !cached && !_chunks.ContainsKey(incoming)) Add(incoming, false);
        foreach (var (region, entry) in regions)
        {
            RoomCandidate candidate = GpuRoom.Region(region, entry.Chunks, entry.Far, room.Center, room.Focus);
            candidates.Add(candidate);
            if (region == room.Region) room.Incoming = candidate;
        }
        if (cached) room.Incoming = GpuRoom.CachedChunk(room.Chunk!.Value, room.Center, room.Focus);
        else if (!regions.ContainsKey(room.Region))
            // Nothing of the region is resident any more: judge it by all its chunks.
            room.Incoming = GpuRoom.Region(room.Region, Enumerable.Range(0, 8).Select(i => ChunkOf(room.Region, i)),
                true, room.Center, room.Focus);
        GpuRoom.Sort(candidates);
        room.Candidates = candidates;
    }

    private bool CanEvict(in RoomCandidate candidate, StreamingFocus? focus)
    {
        // Cached means cheaper to rebuild, not safe to remove from the visible view.
        // Cached candidates still obey the active-distance guard; only distant cached
        // chunks get the first-priority eviction preference.
        if (focus is null) return true;
        double radius = focus.ActiveRenderBlocks;
        if (focus.DrawnBlocks > 0) radius = radius > 0 ? Math.Min(radius, focus.DrawnBlocks) : focus.DrawnBlocks;
        if (radius <= 0) return true;
        int count = candidate.Region ? 8 : 1;
        for (int i = 0; i < count; i++)
        {
            var key = candidate.Region ? ChunkOf(candidate.Key, i) : candidate.Key;
            if (StreamingPolicy.IsWithinActiveRenderDistance(
                key.X, key.Y, key.Z, focus.X, focus.Y, focus.Z, radius,
                focus.ActiveVerticalChunks)) return false;
        }
        return true;
    }

    private bool Frees(in RoomCandidate candidate, GpuShortage shortage)
    {
        bool Chunk((int X, int Y, int Z) key) => shortage switch
        {
            GpuShortage.Light => _chunkLightSlots.ContainsKey(key),
            GpuShortage.Ray or GpuShortage.Shapes or GpuShortage.Materials => _rayChunks.ContainsKey(key),
            _ => _chunks.TryGetValue(key, out ChunkGpuMesh? mesh) && mesh.VertexCapacityBytes > 0
        };
        if (!candidate.Region) return Chunk(candidate.Key);
        for (int i = 0; i < 8; i++)
            if (Chunk(ChunkOf(candidate.Key, i))) return true;
        return shortage == GpuShortage.Vertices && FarMeshBytes(candidate.Key) > 0;
    }

    /// <summary>All chunks and far meshes of a region, at once.</summary>
    private void DropRegion((int X, int Y, int Z) region, string reason)
    {
        for (int i = 0; i < 8; i++)
        {
            var key = ChunkOf(region, i);
            if (!_chunks.ContainsKey(key)) continue;
            EvictChunk(key);
            _evictedChunks.Add(key);
            System.Diagnostics.Trace.WriteLine("[VoxelForge GPU eviction] chunk=" + key + " reason=" + reason);
        }
        if (_farRegions.Remove(new GraphicsRegionKey(region.X, region.Y, region.Z), out FarRegion? state))
            FreeFarMeshes(state);
    }

    private bool FreeSpareFarMeshes()
    {
        long before = _vertexFrees;
        foreach (var (region, state) in _farRegions)
        {
            if (state.Swap.Level != 0 || state.Swap.Swapping || HasFarOnlyChunk(region)) continue;
            for (int level = 1; level <= RegionLod.Levels; level++)
                if (state.At(level).Capacity > 0) FreeFarMesh(state.At(level), forget: true);
        }
        return _vertexFrees != before;
    }

    private GpuSlots SlotUses() => new(
        new SlotUse(_lightSlots.UsedCount, _lightSlots.FreeCount, _light.SlotsPerLayer, _light.LayerBytes,
            _light.SpareLayers),
        new SlotUse(_cellSlots.UsedCount, _cellSlots.FreeCount, _cells.SlotsPerLayer, _cells.LayerBytes,
            _cells.SpareLayers),
        new SlotUse(_shapeSlots.UsedCount, _shapeSlots.FreeCount, _shapeBits.SlotsPerLayer,
            _shapeBits.LayerBytes + _shapeMeta.LayerBytes, Math.Min(_shapeBits.SpareLayers, _shapeMeta.SpareLayers)),
        new SlotUse(_materialSlots.UsedCount, _materialSlots.FreeCount, _shapeMaterials.SlotsPerLayer,
            _shapeMaterials.LayerBytes, _shapeMaterials.SpareLayers),
        FullChunkCount());

    // Read only while the view is capped, so counted only then.
    private int FullChunkCount()
    {
        if (GpuViewCap.Radius == int.MaxValue) return 0;
        int count = 0;
        foreach (ChunkGpuMesh mesh in _chunks.Values)
            if (!mesh.FarOnly) count++;
        return count;
    }

    private void ReportEvictions()
    {
        if (_evictedChunks.Count == 0) return;
        ViewDistanceLowered?.Invoke(MemoryBudget.GpuRadiusCap, _evictedChunks.ToArray());
        _evictedChunks.Clear();
    }
}
