using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private void ProcessPendingUploads(int chunkUploadBudget, long chunkUploadByteBudget, bool processChunkUploads)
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
            ClearRayChunks();
            ClearChunkLight();
            _visibility.Clear();
            foreach (var old in _chunks.Values)
                DeleteChunkGpuMesh(old);
            _chunks.Clear();
            _residentChunks.Clear();
            _residentRegions.Clear();
        }
        else if (removalCount > 0)
        {
            for (int removalIndex = 0; removalIndex < removalCount; removalIndex++)
            {
                var key = _pendingRemovalScratch[removalIndex];
                RemoveRayChunk(key);
                RemoveChunkLight(key);
                _visibility.Remove(key);
                if (_chunks.Remove(key, out var old))
                    DeleteChunkGpuMesh(old);
            }
            // Compact the resident list once for the entire removal batch instead
            // of shifting it once per removed chunk.
            RebuildResidentEntriesFromChunks();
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
            if (pair.Value.IsEmpty)
            {
                RemoveRayChunk(pair.Key);
                RemoveChunkLight(pair.Key);
                // A chunk without faces can still block the view (solid rock).
                _visibility.Set(pair.Key, pair.Value.Connectivity);
                if (_chunks.Remove(pair.Key, out var emptyOld))
                {
                    RemoveResidentChunkEntry(pair.Key);
                    DeleteChunkGpuMesh(emptyOld);
                }
                continue;
            }

            IndexedChunkMesh indexedMesh = pair.Value;
            bool hasPrevious = _chunks.TryGetValue(pair.Key, out var previous);

            // Ray data goes into its own slots first; the previous slots stay in use
            // until the whole replacement is known to fit.
            RayChunkGpu? ray = null;
            if (indexedMesh.Ray is not null && !TryUploadRayChunk(indexedMesh.Ray, out ray))
            {
                RequeueChunkUpload(pair.Key, indexedMesh);
                continue;
            }

            if (indexedMesh.VertexCount == 0)
            {
                // Ray-only chunks need no vertex range, only ordering metadata.
                CommitRayChunk(pair.Key, ray);
                _visibility.Set(pair.Key, indexedMesh.Connectivity);
                var rayMesh = new ChunkGpuMesh(-1, 0, 0, 0, SetChunkLight(pair.Key, indexedMesh.Light));
                UpsertResidentChunkEntry(pair.Key, rayMesh);
                _chunks[pair.Key] = rayMesh;

                if (!hasPrevious)
                    Interlocked.Increment(ref _residentChunkMeshCount);
                Interlocked.Add(ref _residentChunkVertexCount, -(hasPrevious ? previous!.VertexCount : 0));
                Interlocked.Add(ref _residentChunkIndexCount, -(hasPrevious ? previous!.IndexCount : 0));
                Interlocked.Add(ref _residentChunkVertexBufferBytes, -(hasPrevious ? previous!.VertexCapacityBytes : 0));

                if (hasPrevious && previous!.VertexCapacityBytes > 0)
                    _chunkVertexRanges.Free(previous.VertexOffsetBytes, previous.VertexCapacityBytes);
                continue;
            }

            int requiredVertexBytes = checked(indexedMesh.VertexCount * BytesPerVertex);
            int vertexCapacityBytes = NextChunkBufferCapacity(requiredVertexBytes);
            bool reusePreviousRanges = hasPrevious && previous!.VertexCapacityBytes >= vertexCapacityBytes;
            bool resizedPreviousRange = false;
            if (!EnsureSharedQuadIndexBuffer())
            {
                ReleaseRayChunk(ray);
                RequeueChunkUpload(pair.Key, indexedMesh);
                MemoryBudget.NoteGpuRefusal((long)IndexedChunkMeshBuilder.MaxQuadsPerChunk * 6L * sizeof(uint));
                continue;
            }
            if (hasPrevious && previous!.VertexCapacityBytes > 0 && !reusePreviousRanges)
                resizedPreviousRange = _chunkVertexRanges.TryResizeInPlace(
                    previous.VertexOffsetBytes, previous.VertexCapacityBytes, vertexCapacityBytes);
            bool retainPreviousRange = reusePreviousRanges || resizedPreviousRange;
            long bufferGrowthBytes = retainPreviousRange ? 0 : GetRequiredSharedBufferGrowthBytes(vertexCapacityBytes);
            if (bufferGrowthBytes > 0 && MemoryBudget.GpuBytes + bufferGrowthBytes > MemoryBudget.GpuLimitBytes)
            {
                ReleaseRayChunk(ray);
                RequeueChunkUpload(pair.Key, indexedMesh);
                MemoryBudget.NoteGpuRefusal(bufferGrowthBytes);
                continue;
            }
            int vertexOffsetBytes = retainPreviousRange ? previous!.VertexOffsetBytes : -1;
            int committedVertexCapacityBytes = reusePreviousRanges ? previous!.VertexCapacityBytes : vertexCapacityBytes;
            bool allocatedVertexRange = false;
            bool meshCommitted = false;

            if (!retainPreviousRange)
            {
                if (!TryAllocateChunkRange(vertexCapacityBytes, out vertexOffsetBytes))
                {
                    ReleaseRayChunk(ray);
                    RequeueChunkUpload(pair.Key, indexedMesh);
                    MemoryBudget.NoteGpuRefusal(vertexCapacityBytes);
                    continue;
                }
                allocatedVertexRange = true;
            }

            try
            {
                GL.BindVertexArray(_chunkVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
                UploadPackedChunkVertices(vertexOffsetBytes, indexedMesh.Vertices);
                GL.BindVertexArray(0);
                _lastUploadedBytes += requiredVertexBytes;
                var uploadedMesh = new ChunkGpuMesh(vertexOffsetBytes,
                    indexedMesh.VertexCount, indexedMesh.IndexCount,
                    committedVertexCapacityBytes, SetChunkLight(pair.Key, indexedMesh.Light));
                _visibility.Set(pair.Key, indexedMesh.Connectivity);
                UpsertResidentChunkEntry(pair.Key, uploadedMesh);
                _chunks[pair.Key] = uploadedMesh;
                meshCommitted = true;
                CommitRayChunk(pair.Key, ray);

                if (!hasPrevious)
                    Interlocked.Increment(ref _residentChunkMeshCount);
                Interlocked.Add(ref _residentChunkVertexCount, indexedMesh.VertexCount - (hasPrevious ? previous!.VertexCount : 0));
                Interlocked.Add(ref _residentChunkIndexCount, indexedMesh.IndexCount - (hasPrevious ? previous!.IndexCount : 0));
                Interlocked.Add(ref _residentChunkVertexBufferBytes,
                    committedVertexCapacityBytes - (hasPrevious ? previous!.VertexCapacityBytes : 0));

                if (hasPrevious && !retainPreviousRange && previous!.VertexCapacityBytes > 0)
                    _chunkVertexRanges.Free(previous.VertexOffsetBytes, previous.VertexCapacityBytes);
            }
            catch
            {
                GL.BindVertexArray(0);
                RebuildResidentEntriesFromChunks();
                if (!meshCommitted)
                {
                    ReleaseRayChunk(ray);
                    if (allocatedVertexRange) _chunkVertexRanges.Free(vertexOffsetBytes, vertexCapacityBytes);
                    if (resizedPreviousRange)
                        _chunkVertexRanges.TryResizeInPlace(vertexOffsetBytes, vertexCapacityBytes, previous!.VertexCapacityBytes);
                }
                throw;
            }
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
        }
    }

}
