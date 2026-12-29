using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private const int MaxFarChunkBuildsInFlight = 4;
    private const int MaxFirstFarChunkBuildsInFlight = 32;

    private sealed class FarChunkLod
    {
        public long Revision;
        public bool Building;
        public bool Forced;
        public readonly LevelSwap Swap = new();
        private readonly FarMesh[] _meshes = [new(), new(), new()];
        public FarMesh At(int level) => _meshes[level - 1];
    }

    private readonly record struct FarChunkBuild(
        (int X, int Y, int Z) Chunk, FarChunkLod State, int Level, long Revision,
        PackedVoxelVertex[]? Vertices);

    private readonly Dictionary<(int X, int Y, int Z), FarChunkLod> _farChunkLods = new();
    private long FarChunkCapacityEpoch => (long)_vertexFrees + 2L * _chunkVertexBufferCapacityBytes +
        Math.Max(0L, MemoryBudget.GpuLimitBytes - MemoryBudget.GpuBytes);
    private readonly ConcurrentQueue<FarChunkBuild> _farChunkBuilt = new();
    private int _farChunkBuildsInFlight;
    private readonly HashSet<(int X, int Y, int Z)> _farDrawnChunks = new();
    private readonly Dictionary<(int X, int Y, int Z), int> _rayFadeChunks = new();

    // Ray-traced chunks cost more per pixel, so they turn simple a bit nearer.
    private const float RayFarSwitchScale = 0.75f;

    private FarChunkLod? UpdateFarChunk((int X, int Y, int Z) key, Vector3 eye,
        float switchDistance, bool farOnly, double now)
    {
        _farChunkLods.TryGetValue(key, out FarChunkLod? state);
        float distance = RegionLod.DistanceToChunk(eye.X, eye.Y, eye.Z, key.X, key.Y, key.Z);
        (int wanted, bool forced) = RegionLod.Wanted(state?.Swap.Level ?? 0, state?.Forced ?? false,
            distance, switchDistance, farOnly);
        if (state is null)
        {
            if (wanted == 0) return null;
            _farChunkLods.Add(key, state = new FarChunkLod());
        }

        state.Forced = forced;
        LevelSwap swap = state.Swap;
        bool Stale(int level) => level > 0 && state.At(level).BuiltRevision != state.Revision;
        bool Due(int level) => Stale(level) && RegionLod.CanRetryFailedBuild(
            state.At(level).RefusedRevision, state.Revision, state.At(level).RefusedAtCapacityEpoch, FarChunkCapacityEpoch);
        bool hasChunkFallback = _chunks.TryGetValue(key, out ChunkGpuMesh? fallback) && fallback.IndexCount > 0;
        bool hasOldDrawable = hasChunkFallback || _rayChunks.ContainsKey(key);
        int firstDrawableLevel = RegionLod.FirstDrawableLevel(
            state.At(1).HasMesh && !Stale(1),
            state.At(2).HasMesh && !Stale(2),
            state.At(3).HasMesh && !Stale(3));
        bool needsFirstFallback = !hasOldDrawable && swap.Level == 0 && firstDrawableLevel == 0;
        int firstFallbackBuild = 0;
        if (needsFirstFallback)
        {
            for (int level = 1; level <= RegionLod.Levels; level++)
            {
                if (state.At(level).HasMesh && !Stale(level)) continue;
                if (!Due(level)) continue;
                firstFallbackBuild = level;
                break;
            }
        }
        int build = needsFirstFallback
            ? firstFallbackBuild
            : Due(wanted) ? wanted : Due(swap.Level) ? swap.Level : 0;
        bool showsNothing = !hasOldDrawable && swap.Level == 0;
        if (build > 0 && !state.Building &&
            _farChunkBuildsInFlight < (showsNothing ? MaxFirstFarChunkBuildsInFlight : MaxFarChunkBuildsInFlight))
            StartFarChunkBuild(key, state, build);

        if ((swap.Level > 0 && !state.At(swap.Level).HasMesh) ||
            (swap.From > 0 && !state.At(swap.From).HasMesh))
            swap.Drop();

        // With no chunk/ray fallback, show whichever far level became drawable first.
        // Refine to the distance-selected level only after a visible 3D representation exists.
        int target = !hasOldDrawable && swap.Level == 0 && firstDrawableLevel > 0
            ? firstDrawableLevel : wanted;
        bool wasSwapping = swap.Swapping;
        swap.Update(target, target == 0 ||
            (state.At(target).HasMesh && (!Stale(target) || showsNothing)), now);
        if (wasSwapping && !swap.Swapping)
        {
            if (swap.Level > 0) ReleaseFarChunkFallback(key);
            for (int level = 1; level <= RegionLod.Levels; level++)
            {
                if (level == swap.Level) continue;
                FreeFarMesh(state.At(level), forget: true);
            }
        }

        return swap.Level > 0 || swap.Swapping ? state : null;
    }

    private void StartFarChunkBuild((int X, int Y, int Z) key, FarChunkLod state, int level)
    {
        if (!_farChunks.TryGetValue(key, out FarChunk? chunk)) return;
        state.Building = true;
        _farChunkBuildsInFlight++;
        long revision = state.Revision;
        _ = Task.Run(() =>
        {
            PackedVoxelVertex[]? vertices = null;
            try
            {
                vertices = FarRegionMesher.BuildChunkLod(chunk, key.X, key.Y, key.Z, level);
                if (vertices.Length / 4 > IndexedChunkMeshBuilder.MaxQuadsPerChunk) vertices = null;
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"Far chunk build failed: chunk={key} level={level} {exception}");
            }
            finally
            {
                _farChunkBuilt.Enqueue(new FarChunkBuild(key, state, level, revision, vertices));
                Invalidated?.Invoke();
            }
        });
    }

    private void ProcessFarChunkBuilds(Vector3 streamCenter)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_farChunkBuilt.TryPeek(out FarChunkBuild next))
        {
            bool uploads = next.Vertices is { Length: > 0 } &&
                _farChunkLods.TryGetValue(next.Chunk, out FarChunkLod? current) &&
                ReferenceEquals(current, next.State);
            if (uploads && !UploadTimeBudget.MayStartAnother(_frameUploads,
                _frameUploadMilliseconds + System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                _uploadTimeCapMilliseconds))
                break;

            if (uploads) _frameUploads++;
            _farChunkBuilt.TryDequeue(out FarChunkBuild build);
            Interlocked.Decrement(ref _farChunkBuildsInFlight);
            build.State.Building = false;
            if (!_farChunkLods.TryGetValue(build.Chunk, out FarChunkLod? state) ||
                !ReferenceEquals(state, build.State))
                continue;
            if (!RegionLod.CanPublishBuild(build.Revision, state.Revision))
            {
                Invalidated?.Invoke();
                continue;
            }

            FarMesh mesh = state.At(build.Level);
            if (build.Vertices is null)
            {
                mesh.RefusedRevision = build.Revision;
                mesh.RefusedAtCapacityEpoch = FarChunkCapacityEpoch;
                System.Diagnostics.Trace.WriteLine(
                    $"[VoxelForge far-chunk LOD build refusal] chunk={build.Chunk} level={build.Level} revision={build.Revision} reason=mesh-build-failed");
                continue;
            }
            if (build.Vertices.Length == 0)
            {
                // A non-empty FarChunk should produce a drawable 3D proxy. Treat an
                // unexpected empty result as a failed build so the old representation
                // is not replaced by an invisible mesh.
                mesh.RefusedRevision = build.Revision;
                mesh.RefusedAtCapacityEpoch = FarChunkCapacityEpoch;
                System.Diagnostics.Trace.WriteLine(
                    $"[VoxelForge far-chunk LOD build refusal] chunk={build.Chunk} level={build.Level} revision={build.Revision} reason=empty-output");
                continue;
            }
            if (!PlaceFarChunkMesh(build, mesh, streamCenter)) continue;
            mesh.BuiltRevision = build.Revision;
            mesh.VertexCount = build.Vertices.Length;
            mesh.HasMesh = true;
        }
    }

    private bool PlaceFarChunkMesh(in FarChunkBuild build, FarMesh mesh, Vector3 streamCenter)
    {
        PackedVoxelVertex[] vertices = build.Vertices!;
        int capacity = NextChunkBufferCapacity(vertices.Length * BytesPerVertex);
        int oldOffset = mesh.Offset, oldCapacity = mesh.Capacity;
        int offset = -1;

        while (!(EnsureSharedQuadIndexBuffer() && TryAllocateChunkRange(capacity, out offset)))
        {
            // A far LOD may be dropped only when this chunk has another drawable
            // representation (full mesh, ray volume, or retained far-only fallback).
            if (FreeSpareFarChunkMeshes(streamCenter)) continue;

            Interlocked.Increment(ref _farUploadRefusalCount);
            Volatile.Write(ref _lastGpuShortage, (int)GpuShortage.Vertices);
            Interlocked.Exchange(ref _lastRejectedUploadBytes, (long)vertices.Length * BytesPerVertex);
            MemoryBudget.NoteGpuRefusal(capacity);
            mesh.RefusedRevision = build.Revision;
            mesh.RefusedAtCapacityEpoch = FarChunkCapacityEpoch;
            System.Diagnostics.Trace.WriteLine(
                $"[VoxelForge far-chunk LOD refusal] chunk={build.Chunk} level={build.Level} reason=vertex-buffer-capacity " +
                $"bytes={(long)vertices.Length * BytesPerVertex} existingMeshRetained={mesh.HasMesh}");
            return false;
        }

        GL.BindVertexArray(_chunkVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
        if (!UploadPackedChunkVertices(offset, vertices, RegionOf(build.Chunk)))
        {
            GL.BindVertexArray(0);
            _chunkGpuUploadFailed = true;
            _chunkVertexRanges.Free(offset, capacity);
            _vertexFrees++;
            Interlocked.Increment(ref _farUploadRefusalCount);
            Volatile.Write(ref _lastGpuShortage, (int)GpuShortage.Vertices);
            Interlocked.Exchange(ref _lastRejectedUploadBytes, (long)vertices.Length * BytesPerVertex);
            MemoryBudget.NoteGpuRefusal(capacity);
            mesh.RefusedRevision = build.Revision;
            mesh.RefusedAtCapacityEpoch = FarChunkCapacityEpoch;
            System.Diagnostics.Trace.WriteLine(
                $"[VoxelForge far-chunk LOD refusal] chunk={build.Chunk} level={build.Level} revision={build.Revision} reason=driver-upload-failed bytes={(long)vertices.Length * BytesPerVertex}");
            return false;
        }
        GL.BindVertexArray(0);

        if (oldCapacity > 0)
        {
            _chunkVertexRanges.Free(oldOffset, oldCapacity);
            _vertexFrees++;
        }
        (mesh.Offset, mesh.Capacity) = (offset, capacity);
        _lastUploadedBytes += (long)vertices.Length * BytesPerVertex;
        return true;
    }

    /// <summary>
    /// Releases one far LOD owner at a time, farthest first. Its original chunk mesh remains
    /// resident and drawable, so this is a safe per-chunk GPU eviction rather than a region drop.
    /// A refusal marker prevents the same chunk from immediately rebuilding into the same pressure.
    /// </summary>
    private bool FreeSpareFarChunkMeshes(Vector3 streamCenter)
    {
        FarChunkLod? victim = null;
        (int X, int Y, int Z) victimKey = default;
        float farthest = -1f;
        foreach (var (key, state) in _farChunkLods)
        {
            if (state.Swap.Swapping || !_chunks.TryGetValue(key, out ChunkGpuMesh? fallback) ||
                (fallback.IndexCount <= 0 && !_rayChunks.ContainsKey(key)))
                continue;
            float dx = key.X * 16f + 8f - streamCenter.X;
            float dy = key.Y * 16f + 8f - streamCenter.Y;
            float dz = key.Z * 16f + 8f - streamCenter.Z;
            float distance = dx * dx + dy * dy + dz * dz;
            if (distance <= farthest) continue;
            bool ownsMesh = false;
            for (int level = 1; level <= RegionLod.Levels; level++)
                ownsMesh |= state.At(level).Capacity > 0;
            if (!ownsMesh) continue;
            (victim, victimKey, farthest) = (state, key, distance);
        }
        if (victim is null) return false;

        victim.Swap.Drop();
        for (int level = 1; level <= RegionLod.Levels; level++)
            FreeFarMesh(victim.At(level), forget: true);
        long refusedAtFree = FarChunkCapacityEpoch;
        for (int level = 1; level <= RegionLod.Levels; level++)
        {
            FarMesh mesh = victim.At(level);
            mesh.RefusedRevision = victim.Revision;
            mesh.RefusedAtCapacityEpoch = refusedAtFree;
        }
        System.Diagnostics.Trace.WriteLine(
            $"[VoxelForge GPU far-chunk LOD eviction] chunk={victimKey} reason=vertex-buffer pressure fallbackRetained=true");
        return true;
    }

    /// <summary>
    /// A far-only upload can carry a temporary chunk-local fallback. Once this chunk's
    /// independent far mesh has completed its transition, release that fallback range.
    /// The active FarMesh now owns the drawable representation and remains protected.
    /// </summary>
    private void ReleaseFarChunkFallback((int X, int Y, int Z) key)
    {
        if (!_chunks.TryGetValue(key, out ChunkGpuMesh? mesh) || !mesh.FarOnly ||
            mesh.VertexCapacityBytes <= 0)
            return;

        _chunkVertexRanges.Free(mesh.VertexOffsetBytes, mesh.VertexCapacityBytes);
        _vertexFrees++;
        Interlocked.Add(ref _residentChunkVertexCount, -mesh.VertexCount);
        Interlocked.Add(ref _residentChunkIndexCount, -mesh.IndexCount);
        Interlocked.Add(ref _residentChunkVertexBufferBytes, -mesh.VertexCapacityBytes);

        ChunkGpuMesh withoutFallback = mesh with
        {
            VertexOffsetBytes = 0,
            VertexCount = 0,
            IndexCount = 0,
            VertexCapacityBytes = 0
        };
        _chunks[key] = withoutFallback;
        UpsertResidentChunkEntry(key, withoutFallback);
    }

    private void FreeFarChunkLod((int X, int Y, int Z) key)
    {
        if (!_farChunkLods.Remove(key, out FarChunkLod? state)) return;
        for (int level = 1; level <= RegionLod.Levels; level++) FreeFarMesh(state.At(level));
    }

    private void ClearFarChunkLods()
    {
        foreach (var (key, state) in _farChunkLods)
            for (int level = 1; level <= RegionLod.Levels; level++) FreeFarMesh(state.At(level));
        _farChunkLods.Clear();
        _farDrawnChunks.Clear();
        _rayFadeChunks.Clear();
        while (_farChunkBuilt.TryDequeue(out _)) Interlocked.Decrement(ref _farChunkBuildsInFlight);
    }
}
