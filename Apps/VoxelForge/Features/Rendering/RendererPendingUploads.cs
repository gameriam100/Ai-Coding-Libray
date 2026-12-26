using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private void ProcessPendingUploads(int chunkUploadBudget, long chunkUploadByteBudget, bool processChunkUploads,
        Vector3 streamCenter)
    {
        byte[][]? atlasLayers;
        bool clearChunks;
        int removalCount;
        int uploadCount = 0;
        float[] overlayLines, previewSurfaces, selectionFill;
        bool overlayPending, previewPending, selectionPending;

        lock (_commandSync)
        {
            atlasLayers = _atlasUploadPending ? _pendingAtlasLayers : null;
            _pendingAtlasLayers = null;
            _atlasUploadPending = false;

            clearChunks = _clearChunksPending;
            _clearChunksPending = false;

            removalCount = _pendingChunkRemovals.Count;
            if (removalCount > _pendingRemovalScratch.Length)
            {
                int capacity = Math.Max(8, _pendingRemovalScratch.Length);
                while (capacity < removalCount) capacity = checked(capacity * 2);
                Array.Resize(ref _pendingRemovalScratch, capacity);
            }
            if (removalCount > 0)
            {
                _pendingChunkRemovals.CopyTo(_pendingRemovalScratch);
                _pendingChunkRemovals.Clear();
            }

            // A disabled chunk render pass also suspends mesh uploads. Pending
            // results stay queued until the user re-enables chunk rendering.
            if (processChunkUploads)
            {
                long selectedUploadBytes = 0;
                KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh> oversizedUpload = default;
                bool hasOversizedUpload = false;
                int uploadLimit = Math.Clamp(chunkUploadBudget, 1, MaxChunkUploadsPerFrame);
                foreach (var upload in _pendingChunkUploads)
                {
                    if (uploadCount >= uploadLimit) break;
                    long uploadBytes = upload.Value.UploadBytes;
                    if (uploadBytes > chunkUploadByteBudget - selectedUploadBytes)
                    {
                        // Do not let one large mesh block smaller uploads behind it.
                        // If it is the only work available, the fallback below still
                        // allows it to progress instead of remaining queued forever.
                        if (!hasOversizedUpload)
                        {
                            oversizedUpload = upload;
                            hasOversizedUpload = true;
                        }
                        continue;
                    }
                    _pendingUploadScratch[uploadCount++] = upload;
                    selectedUploadBytes += uploadBytes;
                }
                if (uploadCount == 0 && hasOversizedUpload)
                    _pendingUploadScratch[uploadCount++] = oversizedUpload;
                for (int i = 0; i < uploadCount; i++)
                    _pendingChunkUploads.Remove(_pendingUploadScratch[i].Key);
            }

            overlayPending = _overlayLinesPending;
            overlayLines = _pendingOverlayLines;
            _pendingOverlayLines = Array.Empty<float>();
            _overlayLinesPending = false;
            previewPending = _previewSurfacesPending;
            previewSurfaces = _pendingPreviewSurfaces;
            _pendingPreviewSurfaces = Array.Empty<float>();
            _previewSurfacesPending = false;
            selectionPending = _selectionFillPending;
            selectionFill = _pendingSelectionFill;
            _pendingSelectionFill = Array.Empty<float>();
            _selectionFillPending = false;

            // Producers also update this flag while holding _commandSync, so this
            // publication cannot overwrite a concurrently queued command.
            Volatile.Write(ref _pendingGpuWork, HasPendingGpuCommands_NoLock() ? 1 : 0);
        }

        if (atlasLayers is not null) UploadAtlas(atlasLayers);

        if (clearChunks)
        {
            ClearFarRegions();
            ClearRayChunks();
            ClearChunkLight();
            _visibility.Clear();
            foreach (var old in _chunks.Values)
                DeleteChunkGpuMesh(old);
            _chunks.Clear();
            _residentChunks.Clear();
            _residentRegions.Clear();
            ShrinkGpuPools();
        }
        else if (removalCount > 0)
        {
            for (int removalIndex = 0; removalIndex < removalCount; removalIndex++)
            {
                var key = _pendingRemovalScratch[removalIndex];
                SetFarChunk(key, null);
                RemoveRayChunk(key);
                RemoveChunkLight(key);
                _visibility.Remove(key);
                if (_chunks.Remove(key, out var old))
                    DeleteChunkGpuMesh(old);
            }
            // Compact the resident list once for the entire removal batch instead
            // of shifting it once per removed chunk.
            RebuildResidentEntriesFromChunks();
            ReleaseEmptyFarRegions();
        }

        long uploadStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int uploadIndex = 0; uploadIndex < uploadCount; uploadIndex++)
        {
            var pair = _pendingUploadScratch[uploadIndex];
            _pendingUploadScratch[uploadIndex] = default;
            if (!UploadTimeBudget.MayStartAnother(uploadIndex,
                System.Diagnostics.Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds, _uploadTimeCapMilliseconds))
            {
                RequeueChunkUpload(pair.Key, pair.Value);
                continue;
            }
            UploadChunkOrMakeRoom(pair.Key, pair.Value, streamCenter);
            _frameUploads++;
        }
        _frameUploadMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;
        if (_evictedChunks.Count > 0)
        {
            ViewDistanceLowered?.Invoke(MemoryBudget.GpuRadiusCap, _evictedChunks.ToArray());
            _evictedChunks.Clear();
        }

        if (overlayPending)
        {
            _overlayLineVertexCount = UploadColorBuffer(_overlayLineVao, _overlayLineVbo, overlayLines, ref _overlayLineCapacityBytes);
            _lastUploadedBytes += (long)overlayLines.Length * sizeof(float);
        }
        if (previewPending)
        {
            _previewVertexCount = UploadColorBuffer(_previewVao, _previewVbo, previewSurfaces, ref _previewCapacityBytes);
            _lastUploadedBytes += (long)previewSurfaces.Length * sizeof(float);
        }
        if (selectionPending)
        {
            _selectionFillVertexCount = UploadColorBuffer(_selectionFillVao, _selectionFillVbo, selectionFill, ref _selectionFillCapacityBytes);
            _lastUploadedBytes += (long)selectionFill.Length * sizeof(float);
        }

        if (clearChunks || removalCount > 0 || uploadCount > 0)
        {
            // Incremental insert/remove bookkeeping can temporarily shift the first
            // chunk of a region when its former first entry is replaced. Rebuild the
            // compact region ranges once after the whole upload batch from the sorted
            // resident chunk list, so every range is valid before the next draw.
            RebuildResidentRegionEntries();
            ReleaseEmptyFarRegions();
        }
    }

    /// <summary>
    /// Uploads a chunk. When GPU memory runs out, the farthest chunks are dropped first
    /// (the incoming one if nothing is farther) and the view distance is lowered so that
    /// they are not streamed again.
    /// </summary>
    private void UploadChunkOrMakeRoom((int X, int Y, int Z) key, IndexedChunkMesh mesh, Vector3 streamCenter)
    {
        var center = ((int)MathF.Floor(streamCenter.X / 16f), (int)MathF.Floor(streamCenter.Y / 16f),
            (int)MathF.Floor(streamCenter.Z / 16f));
        (int Radius, long Squared) Distance((int X, int Y, int Z) chunk)
        {
            int dx = chunk.X - center.Item1, dy = chunk.Y - center.Item2, dz = chunk.Z - center.Item3;
            return (RegionLod.ChunkRadius(dx, dy, dz), (long)dx * dx + (long)dy * dy + (long)dz * dz);
        }

        List<(int X, int Y, int Z)>? farthestFirst = null;
        int next = 0;
        while (!TryUploadChunk(key, mesh))
        {
            if (farthestFirst is null)
            {
                farthestFirst = new List<(int X, int Y, int Z)>(_chunks.Keys);
                farthestFirst.Sort((a, b) => Distance(b).CompareTo(Distance(a)));
            }
            while (next < farthestFirst.Count && farthestFirst[next] == key) next++;
            var incoming = Distance(key);
            bool dropIncoming = next >= farthestFirst.Count || Distance(farthestFirst[next]).CompareTo(incoming) <= 0;
            var victim = dropIncoming ? key : farthestFirst[next++];
            EvictChunk(victim);
            _evictedChunks.Add(victim);
            GpuViewCap.Lower(Math.Max(1, Distance(victim).Radius - 1));
            if (dropIncoming) return;
        }
    }

    private void EvictChunk((int X, int Y, int Z) key)
    {
        SetFarChunk(key, null);
        RemoveRayChunk(key);
        RemoveChunkLight(key);
        if (_chunks.Remove(key, out var old))
        {
            RemoveResidentChunkEntry(key);
            DeleteChunkGpuMesh(old);
        }
    }

    /// <summary>Changes nothing and returns false when the chunk does not fit.</summary>
    private bool TryUploadChunk((int X, int Y, int Z) key, IndexedChunkMesh mesh)
    {
        if (mesh.IsEmpty)
        {
            SetFarChunk(key, mesh.Far);
            RemoveRayChunk(key);
            RemoveChunkLight(key);
            // A chunk without faces can still block the view (solid rock).
            _visibility.Set(key, mesh.Connectivity);
            if (_chunks.Remove(key, out var emptyOld))
            {
                RemoveResidentChunkEntry(key);
                DeleteChunkGpuMesh(emptyOld);
            }
            return true;
        }

        bool hasPrevious = _chunks.TryGetValue(key, out var previous);
        if (!TryReserveChunkLight(key, mesh.Light, out bool lightAdded)) return false;
        // Ray data goes into its own slots first; the previous slots stay in use
        // until the whole replacement is known to fit.
        RayChunkGpu? ray = null;
        if (mesh.Ray is not null && !TryUploadRayChunk(mesh.Ray, out ray))
        {
            if (lightAdded) RemoveChunkLight(key);
            return false;
        }

        // Ray-only chunks need no vertex range, only ordering metadata.
        int offset = -1, capacity = 0;
        bool reuse = false, resized = false;
        if (mesh.VertexCount > 0)
        {
            capacity = NextChunkBufferCapacity(checked(mesh.VertexCount * BytesPerVertex));
            reuse = hasPrevious && previous!.VertexCapacityBytes >= capacity;
            if (EnsureSharedQuadIndexBuffer())
            {
                if (reuse)
                    (offset, capacity) = (previous!.VertexOffsetBytes, previous.VertexCapacityBytes);
                else if (hasPrevious && previous!.VertexCapacityBytes > 0 && _chunkVertexRanges.TryResizeInPlace(
                    previous.VertexOffsetBytes, previous.VertexCapacityBytes, capacity))
                    (offset, resized) = (previous.VertexOffsetBytes, true);
                else if (!TryAllocateChunkRange(capacity, out offset))
                    offset = -1;
            }
            if (offset < 0)
            {
                ReleaseRayChunk(ray);
                if (lightAdded) RemoveChunkLight(key);
                return false;
            }
            GL.BindVertexArray(_chunkVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
            UploadPackedChunkVertices(offset, mesh.Vertices);
            GL.BindVertexArray(0);
            _lastUploadedBytes += (long)mesh.VertexCount * BytesPerVertex;
        }

        var uploaded = new ChunkGpuMesh(offset, mesh.VertexCount, mesh.IndexCount, capacity,
            SetChunkLight(key, mesh.Light));
        _visibility.Set(key, mesh.Connectivity);
        UpsertResidentChunkEntry(key, uploaded);
        _chunks[key] = uploaded;
        CommitRayChunk(key, ray);
        SetFarChunk(key, mesh.Far);

        if (hasPrevious)
        {
            AccountChunkMeshRemoval(previous!);
            if (!reuse && !resized && previous!.VertexCapacityBytes > 0)
                _chunkVertexRanges.Free(previous.VertexOffsetBytes, previous.VertexCapacityBytes);
        }
        Interlocked.Increment(ref _residentChunkMeshCount);
        Interlocked.Add(ref _residentChunkVertexCount, uploaded.VertexCount);
        Interlocked.Add(ref _residentChunkIndexCount, uploaded.IndexCount);
        Interlocked.Add(ref _residentChunkVertexBufferBytes, capacity);
        return true;
    }

}
