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
        Action<bool>? atlasCompletion;
        bool clearChunks;
        int removalCount;
        int uploadCount = 0;
        float[] overlayLines, previewSurfaces, selectionFill;
        bool overlayPending, previewPending, selectionPending;

        lock (_commandSync)
        {
            atlasLayers = _atlasUploadPending ? _pendingAtlasLayers : null;
            atlasCompletion = _atlasUploadPending ? _pendingAtlasCompletion : null;
            _pendingAtlasLayers = null;
            _pendingAtlasCompletion = null;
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
                // Plain far-only chunks hand over no GPU data, so no upload budget applies.
                _farOnlyUploads.Clear();
                foreach (var upload in _pendingChunkUploads)
                    if (upload.Value.FreeToUpload) _farOnlyUploads.Add(upload);
                foreach (var upload in _farOnlyUploads)
                    _pendingChunkUploads.Remove(upload.Key);
                // Same order as loading: near, then in view, then the rest.
                StreamingFocus? focus = StreamingFocus.Current;
                _uploadOrder.Clear();
                foreach (var upload in _pendingChunkUploads)
                    _uploadOrder.Add((focus is null ? 0 : StreamingPolicy.Priority(
                        upload.Key.X, upload.Key.Y, upload.Key.Z, focus), upload));
                _uploadOrder.Sort(static (left, right) => left.Priority.CompareTo(right.Priority));
                uploadCount = ChunkUploadBudgetPolicy.Select(
                    _uploadOrder,
                    _pendingUploadScratch,
                    Math.Min(chunkUploadBudget, MaxChunkUploadsPerFrame),
                    chunkUploadByteBudget,
                    static candidate => candidate.Upload.Value.UploadBytes,
                    static candidate => candidate.Upload);
                for (int i = 0; i < uploadCount; i++)
                    _pendingChunkUploads.Remove(_pendingUploadScratch[i].Key);
                _uploadOrder.Clear();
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

        if (atlasLayers is not null)
        {
            bool uploaded = UploadAtlas(atlasLayers);
            if (!uploaded) Interlocked.Increment(ref _atlasUploadFailureCount);
            try { atlasCompletion?.Invoke(uploaded); }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"Texture atlas completion callback failed: {exception}");
            }
        }
        else
        {
            try { atlasCompletion?.Invoke(false); } catch { }
        }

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
            long singleUploadStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            long singleUploadBytes = pair.Value.UploadBytes;
            UploadChunkOrMakeRoom(pair.Key, pair.Value, streamCenter);
            double singleUploadMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(singleUploadStarted).TotalMilliseconds;
            if (singleUploadBytes > chunkUploadByteBudget || singleUploadMilliseconds > _uploadTimeCapMilliseconds)
            {
                System.Diagnostics.Trace.WriteLine(
                    "[VoxelForge GPU upload budget exceeded] chunk=" + pair.Key +
                    " bytes=" + singleUploadBytes + " byteBudget=" + chunkUploadByteBudget +
                    " elapsedMs=" + singleUploadMilliseconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                    " timeBudgetMs=" + _uploadTimeCapMilliseconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                    " reason=single chunk upload is atomic at the renderer level");
            }
            _frameUploads++;
        }
        _frameUploadMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;
        foreach (var (key, mesh) in _farOnlyUploads)
            UploadChunkOrMakeRoom(key, mesh, streamCenter);
        int farOnlyCount = _farOnlyUploads.Count;
        _farOnlyUploads.Clear();
        ReportEvictions();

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

        if (clearChunks || removalCount > 0 || uploadCount > 0 || farOnlyCount > 0)
        {
            // Incremental insert/remove bookkeeping can temporarily shift the first
            // chunk of a region when its former first entry is replaced. Rebuild the
            // compact region ranges once after the whole upload batch from the sorted
            // resident chunk list, so every range is valid before the next draw.
            RebuildResidentRegionEntries();
        }
    }

    private bool _chunkGpuUploadFailed;
    private readonly List<KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh>> _farOnlyUploads = new();

    private readonly List<(double Priority, KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh> Upload)>
        _uploadOrder = new();

    /// <summary>
    /// Uploads a chunk. When GPU memory runs out, room is made with what <see cref="GpuRoom"/>
    /// names; with nothing farther left, the incoming chunk is dropped.
    /// </summary>
    private void UploadChunkOrMakeRoom((int X, int Y, int Z) key, IndexedChunkMesh mesh, Vector3 streamCenter)
    {
        // A replacement is transactional: TryUploadChunk keeps the previous resident
        // mesh until the new mesh has acquired all of its light, ray, and vertex storage.
        // If the replacement cannot fit, do not evict the still-valid old mesh here.
        bool replacingResidentChunk = _chunks.ContainsKey(key);
        RoomSearch? room = null;
        ChunkLifecycleRecorder.Record("gpu-upload-attempt", key, mesh.VertexCount, mesh.IndexCount,
            $"replace={replacingResidentChunk}; bytes={mesh.UploadBytes}; rayCells={mesh.Ray?.Cells.Count(cell => cell != 0) ?? 0}; rayShapes={mesh.Ray?.Shapes.Length ?? 0}; far={mesh.Far is not null}");
        while (true)
        {
            _chunkGpuUploadFailed = false;
            if (TryUploadChunk(key, mesh, out GpuShortage shortage))
            {
                ChunkLifecycleRecorder.Record("gpu-upload-accepted", key, mesh.VertexCount, mesh.IndexCount,
                    $"resident={_chunks.ContainsKey(key)}; rayResident={_rayChunks.ContainsKey(key)}; replace={replacingResidentChunk}");
                return;
            }
            // Ray storage did not fit: rebuild this chunk as triangles instead of
            // evicting other chunks or losing its 3D blocks.
            if (mesh.Ray is not null && !mesh.MeshOnly &&
                shortage is GpuShortage.Ray or GpuShortage.Shapes or GpuShortage.Materials)
            {
                RayFallback.Request(key, _chunkGpuUploadFailed);
                ChunkLifecycleRecorder.Record("ray-mesh-backup", key,
                    mesh.VertexCount, mesh.IndexCount, shortage.ToString());
                ThreeDBlockLog.Note("upload", key, "ray data did not fit: rebuilding as triangles", (int)shortage);
                // A resident chunk stays on screen until its triangle version arrives.
                if (replacingResidentChunk) return;
                mesh = mesh with { Ray = null };
                continue;
            }
            if (_chunkGpuUploadFailed)
            {
                // A driver-side upload error is not a capacity shortage. Do not evict
                // unrelated chunks trying to make room for an operation the driver rejected.
                Interlocked.Increment(ref _chunkUploadRefusalCount);
                Volatile.Write(ref _lastGpuShortage, (int)GpuShortage.Vertices);
                Interlocked.Exchange(ref _lastRejectedUploadBytes, mesh.UploadBytes);
                System.Diagnostics.Trace.WriteLine(
                    "[VoxelForge GPU upload rejected] chunk=" + key +
                    " reason=driver-side upload failure bytes=" + mesh.UploadBytes);
                FeatureIssueTracker.Record(
                    "Rendering", "GPU chunk upload",
                    "The graphics driver rejected a chunk upload.",
                    "World", $"Chunk {key}; {mesh.UploadBytes} bytes");
                ChunkLifecycleRecorder.Record("gpu-upload-failed", key, mesh.VertexCount, mesh.IndexCount, "driver error");
                ThreeDBlockLog.Note("upload", key, "refused: graphics driver error");
                if (!replacingResidentChunk) _evictedChunks.Add(key);
                return;
            }
            room ??= new RoomSearch(streamCenter, RegionOf(key), key);
            if (MakeRoom(room, shortage)) continue;
            if ((!replacingResidentChunk || !_rayChunks.ContainsKey(key)) && mesh.Ray is not null && mesh.VertexCount > 0 &&
                shortage is GpuShortage.Ray or GpuShortage.Shapes or GpuShortage.Materials)
            {
                ChunkLifecycleRecorder.Record("ray-dropped-for-budget", key,
                    mesh.VertexCount, mesh.IndexCount, shortage.ToString());
                ThreeDBlockLog.Note("upload", key, "ray data dropped: graphics memory full", (int)shortage);
                mesh = mesh with { Ray = null };
                continue;
            }
            // At this point no lower-priority allocation can be sacrificed without
            // exceeding the active view budget. Record the exact failed upload so the
            // next diagnostics identify GPU pressure instead of looking like a build stall.
            Interlocked.Increment(ref _chunkUploadRefusalCount);
            Volatile.Write(ref _lastGpuShortage, (int)shortage);
            Interlocked.Exchange(ref _lastRejectedUploadBytes, mesh.UploadBytes);
            MemoryBudget.NoteGpuRefusal(mesh.UploadBytes);
            System.Diagnostics.Trace.WriteLine(
                "[VoxelForge GPU upload refused] chunk=" + key +
                " reason=" + shortage + " bytes=" + mesh.UploadBytes +
                " detail=no eligible distant allocation could be evicted");
            if (!replacingResidentChunk)
            {
                EvictChunk(key);
                _evictedChunks.Add(key);
            }
            FeatureIssueTracker.Record(
                "Rendering", "GPU memory",
                "A chunk upload was refused because graphics memory was full.",
                "World", $"Chunk {key}; {shortage}; {mesh.UploadBytes} bytes");
            ChunkLifecycleRecorder.Record("gpu-upload-refused", key, mesh.VertexCount, mesh.IndexCount, shortage.ToString());
            ThreeDBlockLog.Note("upload", key, "refused: graphics memory full", (int)shortage);
            NoteDropped(room.Incoming, shortage);
            return;
        }
    }

    private void EvictChunk((int X, int Y, int Z) key)
    {
        SetFarChunk(key, null);
        RemoveRayChunk(key);
        RemoveChunkLight(key);
        if (_chunks.Remove(key, out var old))
        {
            ChunkLifecycleRecorder.Record("gpu-evicted", key, old.VertexCount, old.IndexCount, "GPU residency eviction");
            RemoveResidentChunkEntry(key);
            DeleteChunkGpuMesh(old);
        }
    }

    /// <summary>Changes nothing and returns false when the chunk does not fit.</summary>
    private bool TryUploadChunk((int X, int Y, int Z) key, IndexedChunkMesh mesh, out GpuShortage shortage)
    {
        shortage = GpuShortage.Light;
        if (mesh.IsEmpty)
        {
            ChunkLifecycleRecorder.Record("gpu-uploaded-empty", key, 0, 0, "empty geometry; visibility occupancy retained");
            if (_rayChunks.ContainsKey(key)) ThreeDBlockLog.Note("upload", key, "removed: new mesh is empty");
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
        if (mesh.Ray is not null && !TryUploadRayChunk(key, mesh.Ray, out ray, out shortage))
        {
            ChunkLifecycleRecorder.Record("ray-upload-rejected", key,
                mesh.Ray.Cells.Count(cell => cell != 0), mesh.Ray.Shapes.Length,
                $"reason={shortage}; boxes={mesh.Ray.Boxes.Length}; driverFailure={_chunkGpuUploadFailed}");
            // Ray texture writes can fail at the driver even when slot reservation succeeded.
            // Those failures are flagged at the exact upload call in TryUploadRayChunk.
            if (lightAdded) RemoveChunkLight(key);
            return false;
        }
        if (ray is not null)
            ChunkLifecycleRecorder.Record("ray-upload-staged", key,
                mesh.Ray!.Cells.Count(cell => cell != 0), mesh.Ray.Shapes.Length,
                $"boxes={mesh.Ray.Boxes.Length}; cellSlot={ray.CellSlot}");

        // Always stage replacement vertices in a separate range. Reusing or resizing
        // the resident range before the upload succeeds can corrupt the last good mesh.
        shortage = GpuShortage.Vertices;
        int offset = -1, capacity = 0;
        if (mesh.VertexCount > 0)
        {
            capacity = NextChunkBufferCapacity(checked(mesh.VertexCount * BytesPerVertex));
            if (EnsureSharedQuadIndexBuffer() && TryAllocateChunkRange(capacity, out offset))
            {
                GL.BindVertexArray(_chunkVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
                bool vertexUploadSucceeded = UploadPackedChunkVertices(offset, mesh.Vertices, key);
                GL.BindVertexArray(0);
                if (!vertexUploadSucceeded)
                {
                    _chunkVertexRanges.Free(offset, capacity);
                    _vertexFrees++;
                    ReleaseRayChunk(ray);
                    if (lightAdded) RemoveChunkLight(key);
                    return false;
                }
                _lastUploadedBytes += (long)mesh.VertexCount * BytesPerVertex;
            }
            if (offset < 0)
            {
                ReleaseRayChunk(ray);
                if (lightAdded) RemoveChunkLight(key);
                return false;
            }
        }

        if (!TrySetChunkLight(key, mesh.Light, out int lightSlot))
        {
            _chunkGpuUploadFailed = true;
            if (capacity > 0)
            {
                _chunkVertexRanges.Free(offset, capacity);
                _vertexFrees++;
            }
            ReleaseRayChunk(ray);
            if (lightAdded) RemoveChunkLight(key);
            return false;
        }

        var uploaded = new ChunkGpuMesh(offset, mesh.VertexCount, mesh.IndexCount, capacity,
            lightSlot, mesh.FarOnly);
        _visibility.Set(key, mesh.Connectivity);
        UpsertResidentChunkEntry(key, uploaded);
        _chunks[key] = uploaded;
        if (mesh.Ray is not null) ThreeDBlockLog.Note("upload", key, "ray data stored");
        else if (_rayChunks.ContainsKey(key)) ThreeDBlockLog.Note("upload", key, "ray data removed: new mesh has none");
        CommitRayChunk(key, ray);
        SetFarChunk(key, mesh.Far);

        if (hasPrevious)
        {
            AccountChunkMeshRemoval(previous!);
            if (previous!.VertexCapacityBytes > 0)
            {
                _chunkVertexRanges.Free(previous.VertexOffsetBytes, previous.VertexCapacityBytes);
                _vertexFrees++;
            }
        }
        Interlocked.Increment(ref _residentChunkMeshCount);
        Interlocked.Add(ref _residentChunkVertexCount, uploaded.VertexCount);
        Interlocked.Add(ref _residentChunkIndexCount, uploaded.IndexCount);
        Interlocked.Add(ref _residentChunkVertexBufferBytes, capacity);
        int committedRayCells = _rayChunks.TryGetValue(key, out RayChunkGpu? committedRay)
            ? committedRay.Volume.Cells.Count(cell => cell != 0)
            : 0;
        int committedRayShapes = committedRay?.Volume.Shapes.Length ?? 0;
        ChunkLifecycleRecorder.Record("gpu-uploaded", key, uploaded.VertexCount, uploaded.IndexCount,
            $"farOnly={uploaded.FarOnly}; bytes={capacity}; rayResident={committedRay is not null}; rayCells={committedRayCells}; rayShapes={committedRayShapes}; residentCount={_chunks.Count}");
        return true;
    }

}
