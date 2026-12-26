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

    private sealed class FarMesh
    {
        public long BuiltRevision = -1;
        public bool HasMesh;
        public int Offset, Capacity, VertexCount;
    }

    private sealed class FarRegion
    {
        public long Revision;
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
            if (_farRegions.TryGetValue(touched, out FarRegion? state)) state.Revision++;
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
        int build = Stale(wanted) ? wanted : Stale(swap.Level) ? swap.Level : 0;
        bool showsNothing = farOnly && swap.Level == 0;
        if (build > 0 && !state.Building &&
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
            for (int level = 1; level <= RegionLod.Levels; level++)
                if (level != swap.Level) FreeFarMesh(state.At(level), forget: true);
        return swap.Level > 0 || swap.Swapping ? state : null;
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
    private void ProcessFarBuilds()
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
            // The region may have been freed while its mesh was being built.
            if (!_farRegions.TryGetValue(build.Region, out FarRegion? state) || !ReferenceEquals(state, build.State))
                continue;
            FarMesh mesh = state.At(build.Level);
            FreeFarMesh(mesh);
            mesh.BuiltRevision = build.Revision;
            if (build.Vertices is null) continue;
            if (build.Vertices.Length > 0)
            {
                int capacity = NextChunkBufferCapacity(build.Vertices.Length * BytesPerVertex);
                // No room: the chunks stay on screen until the region changes.
                if (!EnsureSharedQuadIndexBuffer() || !TryAllocateChunkRange(capacity, out int offset)) continue;
                GL.BindVertexArray(_chunkVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
                UploadPackedChunkVertices(offset, build.Vertices);
                GL.BindVertexArray(0);
                _lastUploadedBytes += (long)build.Vertices.Length * BytesPerVertex;
                (mesh.Offset, mesh.Capacity) = (offset, capacity);
            }
            mesh.VertexCount = build.Vertices.Length;
            mesh.HasMesh = true;
        }
    }

    private void FreeFarMesh(FarMesh mesh, bool forget = false)
    {
        if (mesh.Capacity > 0) _chunkVertexRanges.Free(mesh.Offset, mesh.Capacity);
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
