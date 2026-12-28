using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

/// <summary>
/// Merged meshes of distant 32^3 regions, built off-thread from the chunks' far data, one
/// per level. A region keeps what it shows until the wanted form is ready, then dissolves
/// from one to the other with the dot pattern.
/// </summary>
internal sealed partial class VoxelOpenGlRenderer
{
    // Rebuilds keep their old mesh on screen and can wait; a region that shows nothing cannot.
    private const int MaxFarBuildsInFlight = 4, MaxFirstFarBuildsInFlight = 32;
    private const int FarSettleMilliseconds = 250;

    private sealed class FarMesh
    {
        public long BuiltRevision = -1;
        public bool HasMesh;
        public int Offset, Capacity, VertexCount;
        // A region drawn from its chunks did not get this mesh: no retry until it or the room changes.
        public long RefusedRevision = -1, RefusedAtFree;
    }

    private sealed class FarRegion
    {
        public long Revision;
        public long ChangedAt;
        public bool Building;
        public bool Forced;
        public readonly LevelSwap Swap = new();
        private readonly FarMesh[] _meshes = [new(), new(), new()];
        public FarMesh At(int level) => _meshes[level - 1];
    }

    private readonly record struct FarBuild(
        GraphicsRegionKey Region, FarRegion State, int Level, long Revision, PackedVoxelVertex[]? Vertices);

    private readonly Dictionary<(int X, int Y, int Z), FarChunk> _farChunks = new();
    private readonly Dictionary<GraphicsRegionKey, FarRegion> _farRegions = new();
    private readonly HashSet<GraphicsRegionKey> _farDrawn = new();
    // Level swap of the chunks in a region, for their ray content (RegionFade.Code).
    private readonly Dictionary<GraphicsRegionKey, int> _rayFade = new();
    private readonly ConcurrentQueue<FarBuild> _farBuilt = new();
    private readonly List<GraphicsRegionKey> _farRemovals = new();
    private int _farBuildsInFlight;
    private int _lastFarRegionDrawCount;

    public int LastFarRegionDrawCount => Volatile.Read(ref _lastFarRegionDrawCount);

    /// <summary>Records a chunk's far data and marks every mesh it can change.</summary>
    private void SetFarChunk((int X, int Y, int Z) key, FarChunk? chunk)
    {
        if (chunk is null)
        {
            if (!_farChunks.Remove(key)) return;
        }
        else
        {
            // A chunk that gets its full data has the same far form: nothing to rebuild.
            bool same = _farChunks.TryGetValue(key, out FarChunk? previous) && previous.Same(chunk);
            _farChunks[key] = chunk;
            if (same) return;
        }

        var region = new GraphicsRegionKey(ChunkRegionMath.FloorDivTwo(key.X),
            ChunkRegionMath.FloorDivTwo(key.Y), ChunkRegionMath.FloorDivTwo(key.Z));
        Touch(region);
        // Each chunk is on one outer side of its region per axis; that neighbour culls against it.
        Touch(region with { X = region.X + (key.X == region.X * 2 ? -1 : 1) });
        Touch(region with { Y = region.Y + (key.Y == region.Y * 2 ? -1 : 1) });
        Touch(region with { Z = region.Z + (key.Z == region.Z * 2 ? -1 : 1) });

        void Touch(GraphicsRegionKey touched)
        {
            if (!_farRegions.TryGetValue(touched, out FarRegion? state)) return;
            state.Revision++;
            state.ChangedAt = Environment.TickCount64;
        }
    }

    /// <summary>What a region shows this frame; null draws just its chunks.</summary>
    /// <param name="farOnly">A chunk of the region has far data only and cannot be drawn itself.</param>
    private FarRegion? UpdateFarRegion(GraphicsRegionKey region, Vector3 eye, float switchDistance, bool farOnly,
        double now)
    {
        _farRegions.TryGetValue(region, out FarRegion? state);
        // The far mesh stays up until the full data of all its chunks has arrived.
        (int wanted, bool forced) = RegionLod.Wanted(state?.Swap.Level ?? 0, state?.Forced ?? false,
            RegionLod.DistanceToRegion(eye.X, eye.Y, eye.Z, region.X, region.Y, region.Z), switchDistance, farOnly);
        if (state is null)
        {
            if (wanted == 0) return null;
            _farRegions.Add(region, state = new FarRegion());
        }
        state.Forced = forced;
        LevelSwap swap = state.Swap;
        // A shown mesh may lag an edit by a frame; a swap needs a current one.
        bool Stale(int level) => level > 0 && state.At(level).BuiltRevision != state.Revision;
        // A level that found no room waits, unless the region would show nothing without it.
        bool Due(int level) => Stale(level) && RegionLod.CanRetryFailedBuild(
            state.At(level).RefusedRevision, state.Revision, state.At(level).RefusedAtFree, _vertexFrees);
        int build = Due(wanted) ? wanted : Due(swap.Level) ? swap.Level : 0;
        bool showsNothing = farOnly && swap.Level == 0;
        // Rebuild once chunks stop arriving, not after each one. A region showing nothing never waits.
        bool settling = !showsNothing && Environment.TickCount64 - state.ChangedAt < FarSettleMilliseconds;
        if (build > 0 && settling) Invalidated?.Invoke(); // Ask for another frame so it still builds.
        if (build > 0 && !state.Building && !settling &&
            _farBuildsInFlight < (showsNothing ? MaxFirstFarBuildsInFlight : MaxFarBuildsInFlight))
            StartFarBuild(region, state, build);

        if ((swap.Level > 0 && !state.At(swap.Level).HasMesh) || (swap.From > 0 && !state.At(swap.From).HasMesh))
            swap.Drop();
        bool wasSwapping = swap.Swapping;
        // While chunks stream in, a mesh is rarely current. For chunks that show nothing
        // otherwise, a slightly old one is better.
        swap.Update(wanted, wanted == 0 || (state.At(wanted).HasMesh && (!Stale(wanted) || showsNothing)), now);
        // Keep one mesh per region once the old form has gone.
        if (wasSwapping && !swap.Swapping && swap.Level > 0)
        {
            for (int level = 1; level <= RegionLod.Levels; level++)
                if (level != swap.Level) FreeFarMesh(state.At(level), forget: true);
            // The merged representation is now fully on screen. Release the temporary
            // chunk-local meshes, but retain the far-only chunk metadata and CPU Far data.
            ReleaseFarFallbackChunks(region);
        }
        return swap.Level > 0 || swap.Swapping ? state : null;
    }

    /// <summary>True when chunks with far data only would show nothing without this level's mesh.</summary>
    private static bool NeedsMesh(FarRegion state, int level, bool farOnly)
    {
        int shown = state.Swap.Level;
        return farOnly && !(shown > 0 && shown != level && state.At(shown).HasMesh);
    }

    private void StartFarBuild(GraphicsRegionKey region, FarRegion state, int level)
    {
        var chunks = new FarChunk?[64];
        for (int z = -1; z <= 2; z++)
        for (int y = -1; y <= 2; y++)
        for (int x = -1; x <= 2; x++)
            _farChunks.TryGetValue((region.X * 2 + x, region.Y * 2 + y, region.Z * 2 + z),
                out chunks[x + 1 + 4 * (y + 1 + 4 * (z + 1))]);
        state.Building = true;
        _farBuildsInFlight++;
        long revision = state.Revision;
        _ = Task.Run(() =>
        {
            PackedVoxelVertex[]? vertices = null;
            try
            {
                var output = new List<PackedVoxelVertex>();
                FarRegionMesher.Build((x, y, z) => chunks[x + 1 + 4 * (y + 1 + 4 * (z + 1))], output,
                    level: level);
                if (output.Count / 4 <= IndexedChunkMeshBuilder.MaxQuadsPerChunk) vertices = output.ToArray();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"Far region build failed: {exception}");
            }
            finally
            {
                _farBuilt.Enqueue(new FarBuild(region, state, level, revision, vertices));
                Invalidated?.Invoke();
            }
        });
    }

    /// <summary>
    /// Uploads finished far meshes within what the chunk uploads left of this frame's time
    /// cap; the rest stays queued. Runs with the context current.
    /// </summary>
    private void ProcessFarBuilds(Vector3 streamCenter)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_farBuilt.TryPeek(out FarBuild next))
        {
            bool uploads = next.Vertices is { Length: > 0 } &&
                _farRegions.TryGetValue(next.Region, out FarRegion? current) && ReferenceEquals(current, next.State);
            if (uploads && !UploadTimeBudget.MayStartAnother(_frameUploads,
                _frameUploadMilliseconds + System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                _uploadTimeCapMilliseconds))
                break;
            if (uploads) _frameUploads++;
            _farBuilt.TryDequeue(out FarBuild build);
            _farBuildsInFlight--;
            build.State.Building = false;
            // The region may have been freed or changed while this mesh was being built.
            // Publishing an older snapshot can replace a newer visible region mesh; for a
            // far-only region it can also trigger release of the chunk fallback meshes.
            if (!_farRegions.TryGetValue(build.Region, out FarRegion? state) ||
                !ReferenceEquals(state, build.State))
                continue;
            if (!RegionLod.CanPublishBuild(build.Revision, state.Revision))
            {
                Invalidated?.Invoke();
                continue;
            }
            FarMesh mesh = state.At(build.Level);
            // A null result means the worker failed or exceeded the mesh limit. Keep
            // the last good merged mesh on screen (and keep chunk fallbacks if there is
            // no merged mesh yet) instead of turning a recoverable build failure into a hole.
            if (build.Vertices is null)
            {
                mesh.RefusedRevision = build.Revision;
                mesh.RefusedAtFree = _vertexFrees;
                continue;
            }
            // An empty array is a valid result: all faces in this region are currently hidden.
            if (build.Vertices.Length == 0)
            {
                FreeFarMesh(mesh);
                mesh.BuiltRevision = build.Revision;
                mesh.HasMesh = true;
                continue;
            }
            if (!PlaceFarMesh(build, state, mesh, streamCenter)) continue;
            mesh.BuiltRevision = build.Revision;
            mesh.VertexCount = build.Vertices.Length;
            mesh.HasMesh = true;
        }
        if (_evictedChunks.Count == 0) return;
        RebuildResidentRegionEntries();
        ReleaseEmptyFarRegions();
        ReportEvictions();
    }

    /// <summary>
    /// Uploads a far mesh. The old one is kept until there is a place for the new one. A region
    /// that would show nothing without it gets room like a chunk does, or is dropped as a whole;
    /// any other stays as it is and is tried again when something was freed.
    /// </summary>
    private bool PlaceFarMesh(in FarBuild build, FarRegion state, FarMesh mesh, Vector3 streamCenter)
    {
        PackedVoxelVertex[] vertices = build.Vertices!;
        int requestedCapacity = NextChunkBufferCapacity(vertices.Length * BytesPerVertex);
        bool needed = NeedsMesh(state, build.Level, HasFarOnlyChunk(build.Region));
        int oldOffset = mesh.Offset;
        int oldCapacity = mesh.Capacity;
        bool hasOldMesh = mesh.HasMesh && oldCapacity > 0;
        RoomSearch? room = null;
        int offset = -1;
        int capacity = requestedCapacity;

        // Stage every replacement in a distinct range. Never overwrite or free the
        // currently displayed mesh until the new vertex upload has fully succeeded.
        while (!(EnsureSharedQuadIndexBuffer() && TryAllocateChunkRange(capacity, out offset)))
        {
            if (needed)
            {
                room ??= new RoomSearch(streamCenter, (build.Region.X, build.Region.Y, build.Region.Z), null);
                if (MakeRoom(room, GpuShortage.Vertices)) continue;
            }

            // A valid old mesh is still useful, even when it represents an older
            // snapshot. Keep it rather than evicting the region or creating a hole.
            if (hasOldMesh)
            {
                Interlocked.Increment(ref _farUploadRefusalCount);
                Volatile.Write(ref _lastGpuShortage, (int)GpuShortage.Vertices);
                Interlocked.Exchange(ref _lastRejectedUploadBytes, (long)vertices.Length * BytesPerVertex);
                MemoryBudget.NoteGpuRefusal((long)capacity);
                System.Diagnostics.Trace.WriteLine(
                    "[VoxelForge GPU far-mesh replacement deferred] region=" + build.Region +
                    " reason=Vertices bytes=" + (long)vertices.Length * BytesPerVertex +
                    " oldMeshRetained=true");
                (mesh.RefusedRevision, mesh.RefusedAtFree) = (build.Revision, _vertexFrees);
                return false;
            }

            Interlocked.Increment(ref _farUploadRefusalCount);
            Volatile.Write(ref _lastGpuShortage, (int)GpuShortage.Vertices);
            Interlocked.Exchange(ref _lastRejectedUploadBytes, (long)vertices.Length * BytesPerVertex);
            MemoryBudget.NoteGpuRefusal((long)capacity);
            System.Diagnostics.Trace.WriteLine(
                "[VoxelForge GPU far-mesh upload refused] region=" + build.Region +
                " reason=Vertices bytes=" + (long)vertices.Length * BytesPerVertex);
            if (needed)
            {
                NoteDropped(room!.Incoming, GpuShortage.Vertices);
                var regionKey = (build.Region.X, build.Region.Y, build.Region.Z);
                RoomCandidate regionCandidate = GpuRoom.Region(regionKey,
                    Enumerable.Range(0, 8).Select(i => ChunkOf(regionKey, i)), true, room.Center, room.Focus);
                if (GpuRoom.CanEvict(regionCandidate, StreamingFocus.Current ?? room.Focus))
                {
                    int chunksBefore = _evictedChunks.Count;
                    DropRegion(regionKey, "GPU Vertices pressure; far-mesh upload could not fit");
                    Interlocked.Increment(ref _gpuEvictedRegionCount);
                    int removedChunks = _evictedChunks.Count - chunksBefore;
                    if (removedChunks > 0) Interlocked.Add(ref _gpuEvictedChunkCount, removedChunks);
                }
                else
                {
                    System.Diagnostics.Trace.WriteLine(
                        "[VoxelForge GPU region eviction blocked] region=" + regionKey +
                        " reason=contains chunk intersecting active render distance");
                }
            }
            (mesh.RefusedRevision, mesh.RefusedAtFree) = (build.Revision, _vertexFrees);
            return false;
        }

        GL.BindVertexArray(_chunkVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
        if (!UploadPackedChunkVertices(offset, vertices, (build.Region.X, build.Region.Y, build.Region.Z)))
        {
            GL.BindVertexArray(0);
            _chunkGpuUploadFailed = true;
            _chunkVertexRanges.Free(offset, capacity);
            _vertexFrees++;
            return false;
        }
        GL.BindVertexArray(0);

        // Commit only after the replacement upload succeeded. The old range remains
        // allocated and drawable through every allocation and upload failure path.
        if (oldCapacity > 0)
        {
            _chunkVertexRanges.Free(oldOffset, oldCapacity);
            _vertexFrees++;
        }
        (mesh.Offset, mesh.Capacity) = (offset, capacity);
        _lastUploadedBytes += (long)vertices.Length * BytesPerVertex;
        return true;
    }

    private void ReleaseFarFallbackChunks(GraphicsRegionKey region)
    {
        for (int i = 0; i < 8; i++)
        {
            var key = (region.X * 2 + (i & 1), region.Y * 2 + ((i >> 1) & 1),
                region.Z * 2 + (i >> 2));
            if (!_chunks.TryGetValue(key, out ChunkGpuMesh? mesh) || !mesh.FarOnly ||
                mesh.VertexCapacityBytes <= 0)
                continue;

            _chunkVertexRanges.Free(mesh.VertexOffsetBytes, mesh.VertexCapacityBytes);
            _vertexFrees++;
            Interlocked.Add(ref _residentChunkVertexCount, -mesh.VertexCount);
            Interlocked.Add(ref _residentChunkIndexCount, -mesh.IndexCount);
            Interlocked.Add(ref _residentChunkVertexBufferBytes, -mesh.VertexCapacityBytes);

            var withoutFallback = mesh with
            {
                VertexOffsetBytes = 0,
                VertexCount = 0,
                IndexCount = 0,
                VertexCapacityBytes = 0
            };
            _chunks[key] = withoutFallback;
            UpsertResidentChunkEntry(key, withoutFallback);
        }
    }

    private void FreeFarMesh(FarMesh mesh, bool forget = false)
    {
        if (mesh.Capacity > 0)
        {
            _chunkVertexRanges.Free(mesh.Offset, mesh.Capacity);
            _vertexFrees++;
        }
        mesh.Capacity = mesh.VertexCount = 0;
        mesh.HasMesh = false;
        if (forget) mesh.BuiltRevision = -1;
    }

    private void FreeFarMeshes(FarRegion state)
    {
        for (int level = 1; level <= RegionLod.Levels; level++) FreeFarMesh(state.At(level));
    }

    /// <summary>Drops the meshes of regions that no longer have any chunk on the GPU.</summary>
    private void ReleaseEmptyFarRegions()
    {
        _farRemovals.Clear();
        foreach (GraphicsRegionKey region in _farRegions.Keys)
        {
            bool resident = false;
            for (int i = 0; i < 8 && !resident; i++)
                resident = _chunks.ContainsKey((region.X * 2 + (i & 1), region.Y * 2 + ((i >> 1) & 1),
                    region.Z * 2 + (i >> 2)));
            if (!resident) _farRemovals.Add(region);
        }
        foreach (GraphicsRegionKey region in _farRemovals)
        {
            FreeFarMeshes(_farRegions[region]);
            _farRegions.Remove(region);
        }
    }

    private void ClearFarRegions()
    {
        foreach (FarRegion state in _farRegions.Values) FreeFarMeshes(state);
        _farRegions.Clear();
        _farChunks.Clear();
        _farDrawn.Clear();
        _rayFade.Clear();
    }
}
