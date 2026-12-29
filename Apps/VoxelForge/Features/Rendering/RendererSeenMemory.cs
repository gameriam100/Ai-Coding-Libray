using System;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

/// <summary>
/// Under memory pressure, chunks that are not seen give up their GPU memory and load again
/// when looked at. A chunk that still does not fit is shown in its simple far form.
/// </summary>
internal sealed partial class VoxelOpenGlRenderer
{
    // A chunk is unloaded only well outside the view, and loaded back as it touches it.
    private const float SeenRadius = 13.8565f, KeepRadius = 30f;

    private RenderFrustum _seenFrustum;
    private Vector3 _seenEye;
    private bool _haveSeenFrustum;
    private long _retryEpoch, _retryAfter;
    private readonly HashSet<(int X, int Y, int Z)> _unloadedHidden = new();
    // Edits that did not fit: the old chunk stays on screen until they do.
    private readonly Dictionary<(int X, int Y, int Z), IndexedChunkMesh> _waitingReplacements = new();

    private static Vector3 ChunkCenter((int X, int Y, int Z) key) =>
        new(key.X * 16f + 8f, key.Y * 16f + 8f, key.Z * 16f + 8f);

    /// <summary>True when in view or right beside the camera; true while the view is unknown.</summary>
    private bool IsSeen((int X, int Y, int Z) key, float radius)
    {
        if (!_haveSeenFrustum) return true;
        Vector3 center = ChunkCenter(key);
        return (center - _seenEye).LengthSquared < 32f * 32f || _seenFrustum.IntersectsSphere(center, radius);
    }

    private void UpdateSeenChunks(in RenderFrustum frustum, Vector3 eye)
    {
        (_seenFrustum, _seenEye, _haveSeenFrustum) = (frustum, eye, true);
        if (_unloadedHidden.Count > 0)
        {
            foreach (var key in _unloadedHidden.Where(key => IsSeen(key, SeenRadius)).ToArray())
            {
                _unloadedHidden.Remove(key);
                RayFallback.RequestReload(key);
            }
        }
        if (_waitingReplacements.Count > 0 && _retryEpoch != FarChunkCapacityEpoch &&
            Environment.TickCount64 >= _retryAfter)
        {
            _retryEpoch = FarChunkCapacityEpoch;
            _retryAfter = Environment.TickCount64 + 500;
            foreach (var (key, mesh) in _waitingReplacements.ToArray())
            {
                _waitingReplacements.Remove(key);
                RequeueChunkUpload(key, mesh);
            }
            Invalidated?.Invoke();
        }
    }

    private void ForgetWaiting((int X, int Y, int Z) key)
    {
        _unloadedHidden.Remove(key);
        _waitingReplacements.Remove(key);
    }

    private bool HoldsMemory((int X, int Y, int Z) key, GpuShortage shortage)
    {
        switch (shortage)
        {
            case GpuShortage.Light: return _chunkLightSlots.ContainsKey(key);
            case GpuShortage.Ray:
            case GpuShortage.Shapes:
            case GpuShortage.Materials: return _rayChunks.ContainsKey(key);
        }
        if (_chunks.TryGetValue(key, out ChunkGpuMesh? mesh) && mesh.VertexCapacityBytes > 0) return true;
        if (_farChunkLods.TryGetValue(key, out FarChunkLod? state))
            for (int level = 1; level <= RegionLod.Levels; level++)
                if (state.At(level).Capacity > 0) return true;
        return false;
    }

    /// <summary>Unloads the farthest unseen chunk that holds what ran out.</summary>
    private bool TryEvictHidden(GpuShortage shortage, (int X, int Y, int Z) incoming)
    {
        (int X, int Y, int Z)? victim = null;
        float farthest = -1f;
        foreach (var key in _chunks.Keys)
        {
            if (key == incoming || IsSeen(key, KeepRadius) || !HoldsMemory(key, shortage)) continue;
            float distance = (ChunkCenter(key) - _seenEye).LengthSquared;
            if (distance > farthest) (victim, farthest) = (key, distance);
        }
        if (victim is not { } chosen) return false;
        EvictChunk(chosen);
        RebuildResidentRegionEntries();
        _unloadedHidden.Add(chosen);
        _evictedChunks.Add(chosen);
        Interlocked.Increment(ref _gpuEvictedChunkCount);
        RayFallback.NoteHiddenUnload();
        return true;
    }

    /// <summary>Cubes only until the far mesh, which holds every block, has been built.</summary>
    private static bool TrySimpleForm(ref IndexedChunkMesh mesh)
    {
        if (mesh.Far is null || mesh.Far.IsEmpty) return false;
        if (!mesh.FarOnly || mesh.Ray is not null)
            mesh = mesh with { Ray = null, FarOnly = true };
        else if (mesh.VertexCount > 0 || mesh.Light is not null)
            // Needs no GPU memory to take over.
            mesh = mesh with { Vertices = Array.Empty<PackedVoxelVertex>(), QuadCount = 0, Light = null };
        else
            return false;
        RayFallback.NoteSimpleForm();
        return true;
    }
}