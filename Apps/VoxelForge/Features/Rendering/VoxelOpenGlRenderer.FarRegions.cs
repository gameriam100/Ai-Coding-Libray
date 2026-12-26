using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

/// <summary>
/// One merged mesh per distant 32^3 region, built off-thread from the chunks' far data.
/// A region draws either this mesh or its chunks, never both; until a mesh is ready it
/// keeps drawing the chunks, so swapping leaves no holes.
/// </summary>
internal sealed partial class VoxelOpenGlRenderer
{
    private const int MaxFarBuildsInFlight = 4;

    private sealed class FarRegion
    {
        public long Revision, BuiltRevision = -1;
        public bool Building, Showing, HasMesh;
        public int Offset, Capacity, VertexCount;
    }

    private readonly record struct FarBuild(
        GraphicsRegionKey Region, FarRegion State, long Revision, PackedVoxelVertex[]? Vertices);

    private readonly Dictionary<(int X, int Y, int Z), FarChunk> _farChunks = new();
    private readonly Dictionary<GraphicsRegionKey, FarRegion> _farRegions = new();
    private readonly HashSet<GraphicsRegionKey> _farDrawn = new();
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
        else _farChunks[key] = chunk;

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

    /// <summary>The mesh to draw instead of the region's chunks, or null to draw the chunks.</summary>
    private FarRegion? SelectFarRegion(GraphicsRegionKey region, Vector3 eye, float switchDistance)
    {
        _farRegions.TryGetValue(region, out FarRegion? state);
        bool wanted = RegionLod.WantsFar(state?.Showing ?? false,
            RegionLod.DistanceToRegion(eye.X, eye.Y, eye.Z, region.X, region.Y, region.Z), switchDistance);
        if (!wanted)
        {
            if (state is not null) state.Showing = false;
            return null;
        }
        if (state is null) _farRegions.Add(region, state = new FarRegion());
        if (state.BuiltRevision != state.Revision && !state.Building && _farBuildsInFlight < MaxFarBuildsInFlight)
            StartFarBuild(region, state);
        // A mesh already on screen may lag an edit by a frame; a new swap needs a current one.
        state.Showing = state.HasMesh && (state.Showing || state.BuiltRevision == state.Revision);
        return state.Showing ? state : null;
    }

    private void StartFarBuild(GraphicsRegionKey region, FarRegion state)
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
                FarRegionMesher.Build((x, y, z) => chunks[x + 1 + 4 * (y + 1 + 4 * (z + 1))], output);
                if (output.Count / 4 <= IndexedChunkMeshBuilder.MaxQuadsPerChunk) vertices = output.ToArray();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"Far region build failed: {exception}");
            }
            finally
            {
                _farBuilt.Enqueue(new FarBuild(region, state, revision, vertices));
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
            FreeFarMesh(state);
            state.BuiltRevision = build.Revision;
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
                (state.Offset, state.Capacity) = (offset, capacity);
            }
            state.VertexCount = build.Vertices.Length;
            state.HasMesh = true;
        }
    }

    private void FreeFarMesh(FarRegion state)
    {
        if (state.Capacity > 0) _chunkVertexRanges.Free(state.Offset, state.Capacity);
        state.Capacity = state.VertexCount = 0;
        state.HasMesh = false;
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
            FreeFarMesh(_farRegions[region]);
            _farRegions.Remove(region);
        }
    }

    private void ClearFarRegions()
    {
        foreach (FarRegion state in _farRegions.Values) FreeFarMesh(state);
        _farRegions.Clear();
        _farChunks.Clear();
        _farDrawn.Clear();
    }
}
