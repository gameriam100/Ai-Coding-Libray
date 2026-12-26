using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;
public partial class MainWindow
{
    private void QueueChunkBuild(RenderChunkKey key, bool bypassDebounce = false)
    {
        if (!_renderChunksEnabled) return;
        // Always take the key out: a short-circuit here left built chunks "urgent" for
        // ever, which kept the streaming loop running after every edit.
        bool urgent = _urgentChunkBuilds.Remove(key) | bypassDebounce;
        bool hasBlocks = _cellsByChunk.TryGetValue(key, out var indexedCells) && indexedCells.Count > 0;
        bool hasMicroBlocks = _smallCellsByChunk.TryGetValue(key, out var indexedMicroCells) && indexedMicroCells.Count > 0;
        MicroVoxelRegionBounds microChunkBounds = GetMicroRenderChunkBounds(key);
        MicroVoxelRegionDescriptor[] compressedRegions =
            _smallVoxels.CaptureCompressedRegions(microChunkBounds).ToArray();
        bool hasCompressedRegions = compressedRegions.Length > 0;
        if (!hasBlocks && !hasMicroBlocks && !hasCompressedRegions)
        {
            _urgentChunkBuilds.Remove(key);
            _chunkDirtySince.Remove(key);
            RemoveChunkVisual(key);
            return;
        }
        if (!_openGlAvailable) return;
        EnsureWorkerSchedulerSampling();
        if (_chunkBuildCancellations.ContainsKey(key))
        {
            if (urgent) _urgentChunkBuilds.Add(key);
            return;
        }
        // A known chunk is either already resident or already admitted to the
        // build pipeline. Do not snapshot and mesh it again until an edit or
        // eviction explicitly invalidates its known state.
        if (_chunkMeshesKnown.Contains(key)) return;

        int activeBuilds = Volatile.Read(ref _activeChunkBuildJobs);
        int outstandingLoads = Math.Max(_chunkBuildCancellations.Count, activeBuilds) + _renderBackend.PendingChunkUploadCount;
        if (outstandingLoads >= MemoryBudget.MaxLoadsInFlight || activeBuilds >= WorkerSlotLimit)
        {
            if (urgent) _urgentChunkBuilds.Add(key);
            return;
        }
        if (!urgent && _chunkDirtySince.TryGetValue(key, out var dirtyAt) &&
            (DateTime.UtcNow - dirtyAt).TotalMilliseconds < 120.0) return;

        _chunkMeshesKnown.Add(key);
        Interlocked.Increment(ref _activeChunkBuildJobs);

        // Build generation is advanced when a job starts and invalidated immediately
        // by every subsequent edit. A stale worker can never publish over a new mesh.
        long version = _chunkBuildVersions.Advance(key);
        long snapshotPreparationStart = System.Diagnostics.Stopwatch.GetTimestamp();
        int indexedCellCount = hasBlocks
            ? indexedCells!.Sum(span => span.Length)
            : 0;
        var cells = new BlockCellSnapshot[indexedCellCount];
        // Custom shape arrays are immutable after block creation. Sharing them
        // keeps chunk snapshots allocation-free and lets the baked-shape cache
        // reuse one CPU geometry result across every chunk containing that block.
        var customShapes = new Dictionary<string, BakedCustomShapeSnapshot>(StringComparer.Ordinal);
        var customShapeCells = new List<BlockCellSnapshot>();
        var partialCustomShapeIds = new HashSet<string>(StringComparer.Ordinal);
        int cellCount = 0;
        if (hasBlocks)
        {
            foreach (RleVoxelSpan span in indexedCells!)
            for (int y = span.StartY; y < span.StartY + span.Length; y++)
            {
                var cell = new Cell(span.X, y, span.Z);
                if (!_voxels.TryGetValue(cell, out BlockDefinition? block)) continue;
                if (block.CustomShapeVoxels is { Length: RayVoxelShape.VoxelCount } shape)
                {
                    if (!customShapes.ContainsKey(block.Id))
                    {
                        customShapes.Add(block.Id, new BakedCustomShapeSnapshot(
                            shape,
                            block.CustomShapeMaterials is { Length: RayVoxelShape.VoxelCount } materials ? materials : null,
                            block.CustomShapeColorIds is { Length: > 0 } colorIds ? colorIds : null));
                        if (Array.IndexOf(shape, false) >= 0)
                            partialCustomShapeIds.Add(block.Id);
                    }
                    customShapeCells.Add(new BlockCellSnapshot(cell, block.Id));
                }
                cells[cellCount++] = new BlockCellSnapshot(cell, block.Id);
            }
        }
        if (cellCount != cells.Length) Array.Resize(ref cells, cellCount);
        var smallCells = new SmallBlockSnapshot[hasMicroBlocks ? indexedMicroCells!.Count : 0];
        int smallCellCount = 0;
        if (hasMicroBlocks)
        {
            foreach (var cell in indexedMicroCells!)
                if (_smallVoxels.TryGetValue(cell, out ushort materialId))
                    smallCells[smallCellCount++] = new SmallBlockSnapshot(cell, _materials.GetBlock(materialId).Id);
        }
        if (smallCellCount != smallCells.Length) Array.Resize(ref smallCells, smallCellCount);
        long compressedCellCount = 0;
        foreach (MicroVoxelRegionDescriptor descriptor in compressedRegions)
        {
            long count = descriptor.CountOccupied(microChunkBounds);
            compressedCellCount = compressedCellCount > long.MaxValue - count
                ? long.MaxValue
                : compressedCellCount + count;
        }
        long inputCellCountLong = (long)cells.Length + smallCells.Length;
        inputCellCountLong = inputCellCountLong > long.MaxValue - compressedCellCount
            ? long.MaxValue
            : inputCellCountLong + compressedCellCount;
        int inputCellCount = (int)Math.Min(int.MaxValue, inputCellCountLong);


        int originX = key.X * RenderChunkSize;
        int originY = key.Y * RenderChunkSize;
        int originZ = key.Z * RenderChunkSize;

        bool hasPlainBlockCells = false;
        foreach (BlockCellSnapshot entry in cells)
        {
            if (customShapes.ContainsKey(entry.BlockId)) continue;
            hasPlainBlockCells = true;
            break;
        }
        bool useSunlightShading = _blockSunlightShadingEnabled && hasPlainBlockCells;
        SkylightHeightSnapshot skylight = default;
        if (useSunlightShading)
        {
            // Cache an 18x18 surface-height halo. The worker uses it to seed open-air
            // light, then propagates that light through connected cave openings.
            int sunlightSizeX = RenderChunkSize + 2;
            int sunlightSizeZ = RenderChunkSize + 2;
            var surfaceHeights = new int[sunlightSizeX * sunlightSizeZ];
            for (int localZ = 0; localZ < sunlightSizeZ; localZ++)
            for (int localX = 0; localX < sunlightSizeX; localX++)
            {
                surfaceHeights[localX + sunlightSizeX * localZ] =
                    _voxels.GetSurfaceHeight(originX + localX - 1, originZ + localZ - 1, WorldHeight);
            }
            skylight = new SkylightHeightSnapshot(
                surfaceHeights, originX - 1, originZ - 1, sunlightSizeX, sunlightSizeZ);
        }

        int minX = originX - 1, minY = Math.Max(0, originY - 1), minZ = originZ - 1;
        int maxX = originX + RenderChunkSize;
        int maxY = Math.Min(WorldHeight - 1, originY + RenderChunkSize);
        int maxZ = originZ + RenderChunkSize;

        // Capture only immutable column transitions on the UI thread. Expanding
        // those transitions into 5,832 occupancy cells now happens on the worker.
        var occupancyColumns = cellCount > 0
            ? new ChunkOccupancyColumnSnapshot[(RenderChunkSize + 2) * (RenderChunkSize + 2)]
            : Array.Empty<ChunkOccupancyColumnSnapshot>();
        int occupancyColumnIndex = 0;
        if (cellCount > 0)
        {
            for (int x = minX; x <= maxX; x++)
            for (int z = minZ; z <= maxZ; z++)
            {
                RleSurfaceTransition[] transitions = _voxels.GetColumnTransitions(x, z, minY, maxY + 1).ToArray();
                bool fallbackOccupied = transitions.Length == 0 && _voxels.ContainsKey(new Cell(x, minY, z));
                occupancyColumns[occupancyColumnIndex++] = new ChunkOccupancyColumnSnapshot(
                    x - originX + 1, z - originZ + 1, fallbackOccupied, transitions);
            }
        }

        // Partial custom blocks are not full-cell solids for the sunlight flood.
        // Keep only the boundary indices needed to correct the one-cell halo.
        var boundaryPartialCustomIndices = new List<int>();
        if (cellCount > 0)
        {
            for (int z = 0; z < 18; z++)
            for (int y = 0; y < 18; y++)
            for (int x = 0; x < 18; x++)
            {
                if (x is > 0 and < 17 && y is > 0 and < 17 && z is > 0 and < 17) continue;
                Cell boundaryCell = new(originX + x - 1, originY + y - 1, originZ + z - 1);
                if (!_voxels.TryGetValue(boundaryCell, out var block) ||
                    block.CustomShapeVoxels is not { Length: RayVoxelShape.VoxelCount } shape) continue;

                if (!customShapes.ContainsKey(block.Id))
                    customShapes.Add(block.Id, new BakedCustomShapeSnapshot(
                        shape,
                        block.CustomShapeMaterials is { Length: RayVoxelShape.VoxelCount } materials ? materials : null,
                        block.CustomShapeColorIds is { Length: > 0 } colorIds ? colorIds : null));
                customShapeCells.Add(new BlockCellSnapshot(boundaryCell, block.Id));

                bool partial = partialCustomShapeIds.Contains(block.Id);
                if (!partial)
                {
                    partial = Array.IndexOf(shape, false) >= 0;
                    if (partial) partialCustomShapeIds.Add(block.Id);
                }
                if (partial)
                    boundaryPartialCustomIndices.Add(x + 18 * (y + 18 * z));
            }
        }
        int[] boundaryPartialCustomSnapshot = boundaryPartialCustomIndices.ToArray();
        BlockCellSnapshot[] customShapeCellsSnapshot = customShapeCells.ToArray();
        var rayBlockShapes = new Dictionary<string, (bool[] Occupancy, byte[]? Materials, string[]? MaterialIds)>(
            customShapes.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, BakedCustomShapeSnapshot> pair in customShapes)
            rayBlockShapes.Add(pair.Key, (
                pair.Value.Occupancy,
                pair.Value.Materials,
                pair.Value.MaterialIds));
        var buildCancellation = CancellationTokenSource.CreateLinkedTokenSource(_renderShutdown.Token);
        _chunkBuildCancellations[key] = buildCancellation;
        var token = buildCancellation.Token;
        string[] partialCustomShapeIdsSnapshot = partialCustomShapeIds.ToArray();
        BlockLightSource[] lightSources = hasPlainBlockCells || smallCells.Length > 0 || compressedRegions.Length > 0
            ? CaptureBlockLightSourcesForChunk(key)
            : Array.Empty<BlockLightSource>();
        // Worker jobs must never read the live UI-owned material lookup while the
        // editor can rebuild it after a texture/resource change.
        var layerBasesSnapshot = new Dictionary<string, int>(_blockLayerBases, StringComparer.OrdinalIgnoreCase);
        var materialLayerBasesSnapshot = new Dictionary<ushort, int>();
        foreach (KeyValuePair<string, int> pair in layerBasesSnapshot)
            if (_materials.TryGetId(pair.Key, out ushort materialId))
                materialLayerBasesSnapshot[materialId] = pair.Value;
        _performancePhases.RecordRenderSnapshotPreparation(
            (System.Diagnostics.Stopwatch.GetTimestamp() - snapshotPreparationStart) *
            1000.0 / System.Diagnostics.Stopwatch.Frequency);
        bool greedyMeshing = _greedyMeshingEnabled;
        bool faceCulling = _blockFaceCullingEnabled;
        bool ambientOcclusion = _blockAmbientOcclusionEnabled;
        _ = Task.Run(async () =>
        {
            long queueStart = System.Diagnostics.Stopwatch.GetTimestamp();
            await _meshBuildGate.WaitAsync(token).ConfigureAwait(false);
            double queueWaitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - queueStart) *
                1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _performancePhases.RecordChunkMeshQueueWait(queueWaitMs);
            int concurrencyLevel = _cpuWorkerScheduler.WorkerStarted();
            try
            {
                token.ThrowIfCancellationRequested();
                long meshBuildStart = System.Diagnostics.Stopwatch.GetTimestamp();
                long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                bool buildCompleted = false;
                try
                {
                    byte[] occupancy;
                    if (cells.Length > 0)
                    {
                        occupancy = ChunkOccupancySnapshotBuilder.Build(
                            originY, minY, maxY, occupancyColumns, token);
                        var partialShapeLookup = new HashSet<string>(
                            partialCustomShapeIdsSnapshot, StringComparer.Ordinal);
                        foreach (BlockCellSnapshot entry in cells)
                        {
                            if (!partialShapeLookup.Contains(entry.BlockId)) continue;
                            int x = entry.Cell.X - originX + 1;
                            int y = entry.Cell.Y - originY + 1;
                            int z = entry.Cell.Z - originZ + 1;
                            occupancy[x + 18 * (y + 18 * z)] = 0;
                        }
                        foreach (int index in boundaryPartialCustomSnapshot)
                            occupancy[index] = 0;
                    }
                    else
                    {
                        occupancy = new byte[18 * 18 * 18];
                    }

                    byte[] ambientLightLevels;
                    if (useSunlightShading)
                        ambientLightLevels = BuildAmbientLightMap(occupancy, skylight, originY, token);
                    else
                    {
                        ambientLightLevels = new byte[18 * 18 * 18];
                        Array.Fill(ambientLightLevels, (byte)7);
                    }

                    RayVoxelChunkData rayVoxelData = BuildRayVoxelChunkData(
                        key, cells, rayBlockShapes, smallCells, compressedRegions, layerBasesSnapshot,
                        materialLayerBasesSnapshot, occupancy, ambientLightLevels, lightSources, token);

                    var vertices = new List<PackedVoxelVertex>();
                    var detailBatches = new List<DetailBatch>();
                    int baseQuadCount = 0;

                    // Retain the original mesh implementation as a one-line developer
                    // fallback while the unified DDA path is validated on Windows GPUs.
                    if (!UseUnifiedHierarchicalRayVoxelRendering)
                    {
                        BlockCellSnapshot[] plainCells = Array.FindAll(cells,
                            entry => !customShapes.ContainsKey(entry.BlockId));
                        if (plainCells.Length > 0)
                            BuildGreedyChunkVertices(key, plainCells, occupancy, ambientLightLevels,
                                lightSources, layerBasesSnapshot, greedyMeshing, faceCulling,
                                ambientOcclusion, useSunlightShading,
                                (key.X & 1) * RenderChunkSize, (key.Y & 1) * RenderChunkSize,
                                (key.Z & 1) * RenderChunkSize, vertices, token);

                        baseQuadCount = vertices.Count / 4;
                        if (customShapes.Count > 0)
                        {
                            var shapeLookup = new BakedBlockShapeLookup();
                            var bakedShapesById = new Dictionary<string, BakedBlockShape>(customShapes.Count, StringComparer.Ordinal);
                            foreach (KeyValuePair<string, BakedCustomShapeSnapshot> pair in customShapes)
                            {
                                token.ThrowIfCancellationRequested();
                                bakedShapesById.Add(pair.Key, shapeLookup.GetOrBake(
                                    pair.Key, pair.Value.Occupancy, pair.Value.Materials, pair.Value.MaterialIds));
                            }

                            var shapeAt = new BakedBlockShape?[18 * 18 * 18];
                            foreach (BlockCellSnapshot shapeCell in customShapeCellsSnapshot)
                            {
                                if (!bakedShapesById.TryGetValue(shapeCell.BlockId, out BakedBlockShape? baked)) continue;
                                int x = shapeCell.Cell.X - originX + 1;
                                int y = shapeCell.Cell.Y - originY + 1;
                                int z = shapeCell.Cell.Z - originZ + 1;
                                if ((uint)x < 18 && (uint)y < 18 && (uint)z < 18)
                                    shapeAt[x + 18 * (y + 18 * z)] = baked;
                            }

                            var bakedInstances = new List<BakedBlockInstance>();
                            foreach (BlockCellSnapshot entry in cells)
                                if (bakedShapesById.TryGetValue(entry.BlockId, out BakedBlockShape? baked))
                                    bakedInstances.Add(new BakedBlockInstance(entry.Cell, entry.BlockId, baked));

                            if (bakedInstances.Count > 0)
                            {
                                var detailVertices = new List<PackedVoxelVertex>();
                                baseQuadCount = BuildBakedBlockVertices(key, bakedInstances, occupancy, shapeAt,
                                    layerBasesSnapshot, faceCulling,
                                    (key.X & 1) * RenderChunkSize, (key.Y & 1) * RenderChunkSize,
                                    (key.Z & 1) * RenderChunkSize, vertices, detailVertices, token, detailBatches);
                                if (vertices.Count + detailVertices.Count <= IndexedChunkMeshBuilder.MaxQuadsPerChunk * 4)
                                    vertices.AddRange(detailVertices);
                            }
                        }
                    }

                    IndexedChunkMesh indexedMesh = IndexedChunkMeshBuilder.BuildPacked(vertices, baseQuadCount, token)
                        with { RayVoxelData = rayVoxelData, Details = detailBatches.ToArray() };
                    buildCompleted = true;
                    return indexedMesh;
                }
                finally
                {
                    double meshBuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - meshBuildStart) *
                        1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    long allocatedBytes = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocationStart);
                    if (buildCompleted)
                    {
                        _performancePhases.RecordChunkMeshBuild(meshBuildMs, allocatedBytes, inputCellCount, _cpuWorkerScheduler.ActiveWorkers);
                        _cpuWorkerScheduler.RecordBuild(concurrencyLevel, meshBuildMs, allocatedBytes, inputCellCount);
                    }
                }
            }
            finally
            {
                _cpuWorkerScheduler.WorkerFinished();
                _meshBuildGate.Release();
            }
        }, token).ContinueWith(task =>
        {
            string? error = task.IsFaulted ? task.Exception?.GetBaseException().Message : null;
            if (task.IsCanceled) _cpuWorkerScheduler.RecordCancelled();
            else if (task.IsFaulted) _cpuWorkerScheduler.RecordFailed();
            buildCancellation.Dispose();
            Interlocked.Decrement(ref _activeChunkBuildJobs);
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_chunkBuildCancellations.TryGetValue(key, out var current) &&
                        ReferenceEquals(current, buildCancellation))
                        _chunkBuildCancellations.Remove(key);

                    if (task.IsCompletedSuccessfully)
                        ApplyChunkBuildResult(key, version, task.Result);
                    else if (task.IsCanceled && _chunkBuildVersions.IsCurrent(key, version))
                    {
                        // A cancelled job that still owns the current generation did
                        // not publish a mesh. Release its known marker so streaming can retry.
                        _chunkMeshesKnown.Remove(key);
                        _urgentChunkBuilds.Add(key);
                    }
                    else if (task.IsFaulted && _chunkBuildVersions.IsCurrent(key, version))
                    {
                        _chunkMeshesKnown.Remove(key);
                        ShowStatus($"Chunk render failed: {error ?? "Unknown mesh error."}");
                    }

                    DrainUrgentChunkBuilds();
                    _chunkBuildQueueDirty = true;
                    if (_openGlAvailable && _renderChunksEnabled) ContinueChunkStreaming();
                }));
            }
            catch (InvalidOperationException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

}
