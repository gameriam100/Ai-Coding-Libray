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
    // Shown in the copied diagnostics. The peak is approximate across workers.
    private double _lastMeshBuildMs, _peakMeshBuildMs;
    private double _lastSkylightMapMs, _peakSkylightMapMs;
    private double _lastLightVolumeMs, _peakLightVolumeMs;
    private double _lastLightingPrepMs, _peakLightingPrepMs;

    private static void RecordLightingElapsed(ref double last, ref double peak, long startedAt)
    {
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        Volatile.Write(ref last, elapsed);
        double current;
        do
        {
            current = Volatile.Read(ref peak);
            if (elapsed <= current) return;
        }
        while (Interlocked.CompareExchange(ref peak, elapsed, current) != current);
    }
    private long _lastChunkFailureStatusTicks;

    private readonly record struct ChunkBlockSpanSnapshot(
        RleVoxelSpan Span, string BlockId, bool HasCustomShape);

    private void QueueChunkBuild(RenderChunkKey key, bool bypassDebounce = false, bool draft = false)
    {
        try
        {
            QueueChunkBuildCore(key, bypassDebounce, draft);
        }
        catch (Exception error)
        {
            // Dispatcher-side world-data capture runs before the worker is started.
            // If it throws after admission, roll back that reservation so one bad chunk
            // cannot permanently consume a worker slot or remain marked as "known".
            bool hadReservation = _chunkBuildCancellations.Remove(key, out CancellationTokenSource? pending);
            ChunkLifecycleRecorder.Record("queue-failed", (key.X, key.Y, key.Z),
                detail: error.GetType().Name + ": " + error.Message);
            if (pending is not null)
            {
                try { pending.Cancel(); } catch (ObjectDisposedException) { }
                pending.Dispose();
            }
            if (hadReservation)
                Interlocked.Decrement(ref _activeChunkBuildJobs);

            bool releasedKnown = _chunkMeshesKnown.Remove(key);
            if (hadReservation || releasedKnown)
                SetChunkBytes(key, 0);
            _chunkMeshesRefused.Remove(key);
            _urgentChunkBuilds.Remove(key);
            _chunkBuildQueueDirty = true;
            FeatureIssueTracker.Record(
                "World", "Chunk build queue", "A chunk build could not be queued.",
                "Rendering", error.GetType().Name);
            System.Diagnostics.Trace.WriteLine($"Chunk queue admission failed for {key}: {error}");
            ShowStatus("Chunk queue failed");
            ScheduleChunkStreaming();
        }
    }

    private void QueueChunkBuildCore(RenderChunkKey key, bool bypassDebounce, bool draft)
    {
        if (!_renderChunksEnabled) return;
        // Layer bases captured below must match the atlas the renderer will hold.
        SyncBlockAtlas();
        if (!IsBlockAtlasReady)
        {
            _chunkBuildQueueDirty = true;
            return;
        }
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

        // A rebuild of a chunk that had its full data keeps it, so its look does not change.
        // A draft is far data for a chunk that needs more; it goes back for that.
        bool farNow = IsFarOnlyNow(key);
        bool farOnly = draft || (farNow && (!_chunkMeshesStale.Contains(key) || _farOnlyChunks.Contains(key)));
        draft &= !farNow;
        long snapshotPreparationStart = System.Diagnostics.Stopwatch.GetTimestamp();
        // Copy the compact RLE span list and resolve each material once on the
        // dispatcher. Expanding spans into per-voxel snapshots is pure work and now
        // runs with the mesh worker instead of blocking input/render callbacks.
        RleVoxelSpan[] indexedSpanSnapshot = hasBlocks ? indexedCells!.ToArray() : [];
        var blockSpanSnapshots = new ChunkBlockSpanSnapshot[indexedSpanSnapshot.Length];
        var customShapes = new Dictionary<string, BakedCustomShapeSnapshot>(StringComparer.Ordinal);
        var partialCustomShapeIds = new HashSet<string>(StringComparer.Ordinal);
        int blockCellCount = 0;
        for (int i = 0; i < indexedSpanSnapshot.Length; i++)
        {
            RleVoxelSpan span = indexedSpanSnapshot[i];
            if (!_materials.TryGetBlock(span.VoxelType, out BlockDefinition? block) || block is null)
                continue;
            bool hasCustomShape = block.CustomShapeVoxels is { Length: RayShapeData.VoxelCount };
            if (hasCustomShape && !customShapes.ContainsKey(block.Id))
            {
                bool[] shape = block.CustomShapeVoxels!;
                customShapes.Add(block.Id, new BakedCustomShapeSnapshot(
                    shape,
                    block.CustomShapeMaterials is { Length: RayShapeData.VoxelCount } materials ? materials : null,
                    block.CustomShapeColorIds is { Length: > 0 } colorIds ? colorIds : null));
                if (Array.IndexOf(shape, false) >= 0)
                    partialCustomShapeIds.Add(block.Id);
            }
            blockSpanSnapshots[i] = new ChunkBlockSpanSnapshot(span, block.Id, hasCustomShape);
            blockCellCount = checked(blockCellCount + span.Length);
        }
        // Custom shape arrays are immutable after block creation. Sharing them
        // keeps the snapshot small and lets the baked-shape cache reuse one CPU
        // geometry result across every chunk containing that block.
        var boundaryCustomShapeCells = new List<BlockCellSnapshot>();

        var smallCells = new SmallBlockSnapshot[hasMicroBlocks ? indexedMicroCells!.Count : 0];
        int smallCellCount = 0;
        if (hasMicroBlocks)
        {
            foreach (var cell in indexedMicroCells!)
                if (_smallVoxels.TryGetValue(cell, out ushort materialId))
                    smallCells[smallCellCount++] = new SmallBlockSnapshot(cell, _materials.GetBlock(materialId).Id);
        }
        if (smallCellCount != smallCells.Length) Array.Resize(ref smallCells, smallCellCount);
        int originX = key.X * RenderChunkSize;
        int originY = key.Y * RenderChunkSize;
        int originZ = key.Z * RenderChunkSize;

        bool hasLooseVoxels = smallCells.Length > 0 || hasCompressedRegions;
        BlockLightSource[] lightSources = blockCellCount > 0 || smallCells.Length > 0 || compressedRegions.Length > 0
            ? CaptureBlockLightSourcesForChunk(key)
            : Array.Empty<BlockLightSource>();
        // Far-only meshes need a light volume only when a lamp or a roof requires it.
        // Full-detail chunks can inspect their captured columns below before running the
        // expensive sunlight flood; open full-cube columns stay on the default full-sun slot.
        bool hasPartialCustomShapes = partialCustomShapeIds.Count > 0;
        bool farOnlyHasShadows = farOnly && _blockSunlightShadingEnabled &&
            (hasPartialCustomShapes || HasShadedCells(key, hasBlocks ? indexedCells! : []));
        bool lit = !farOnly || lightSources.Length > 0 || farOnlyHasShadows;
        bool considerSunlight = _blockSunlightShadingEnabled &&
            (blockCellCount > 0 || hasLooseVoxels) && (!farOnly || farOnlyHasShadows);
        SkylightHeightSnapshot skylight = default;
        // Microvoxels only need the surroundings when a block can shade them.
        bool captureOccupancy = lit && blockCellCount > 0;
        if (considerSunlight)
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
                captureOccupancy |= surfaceHeights[localX + sunlightSizeX * localZ] >= originY;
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
        var occupancyColumns = captureOccupancy
            ? new ChunkOccupancyColumnSnapshot[(RenderChunkSize + 2) * (RenderChunkSize + 2)]
            : Array.Empty<ChunkOccupancyColumnSnapshot>();
        int occupancyColumnIndex = 0;
        if (captureOccupancy)
        {
            for (int x = minX; x <= maxX; x++)
            for (int z = minZ; z <= maxZ; z++)
            {
                RleSurfaceTransition[] transitions = _voxels.GetColumnTransitions(x, z, minY, maxY + 1).ToArray();
                bool fallbackOccupied = transitions.Length == 0 && _voxels.ContainsKey(new Cell(x, minY, z));
                occupancyColumns[occupancyColumnIndex++] = LightColumn(new ChunkOccupancyColumnSnapshot(
                    x - originX + 1, z - originZ + 1, fallbackOccupied, transitions), new Cell(x, minY, z));
            }
        }

        // Air under a roof gets its skylight through other air, possibly from beyond the
        // one-cell halo. Capture a wider ring then, so neighbouring chunks agree.
        bool coveredAir = false;
        if (considerSunlight)
            foreach (ChunkOccupancyColumnSnapshot column in occupancyColumns)
            {
                if (!ChunkOccupancySnapshotBuilder.HasAirBelow(column.Transitions, column.FallbackOccupied,
                    minY, maxY, skylight.GetSurfaceHeight(originX + column.LocalX - 1, originZ + column.LocalZ - 1)))
                    continue;
                coveredAir = true;
                break;
            }
        bool useSunlightShading = ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            _blockSunlightShadingEnabled, farOnly, blockCellCount > 0, hasLooseVoxels,
            hasPartialCustomShapes, coveredAir);
        var paddedColumns = Array.Empty<ChunkOccupancyColumnSnapshot>();
        int paddedMinY = Math.Max(0, originY - 1 - LightPadding);
        int paddedMaxY = Math.Min(WorldHeight - 1, originY + RenderChunkSize + LightPadding);
        if (coveredAir)
        {
            _chunksWithCoveredAir.Add(key);
            const int size = RenderChunkSize + 2 + 2 * LightPadding;
            paddedColumns = new ChunkOccupancyColumnSnapshot[size * size];
            var heights = new int[size * size];
            int baseX = originX - 1 - LightPadding, baseZ = originZ - 1 - LightPadding;
            for (int z = 0, i = 0; z < size; z++)
            for (int x = 0; x < size; x++, i++)
            {
                heights[i] = _voxels.GetSurfaceHeight(baseX + x, baseZ + z, WorldHeight);
                RleSurfaceTransition[] transitions =
                    _voxels.GetColumnTransitions(baseX + x, baseZ + z, paddedMinY, paddedMaxY + 1).ToArray();
                bool fallbackOccupied = transitions.Length == 0 &&
                    _voxels.ContainsKey(new Cell(baseX + x, paddedMinY, baseZ + z));
                paddedColumns[i] = LightColumn(new ChunkOccupancyColumnSnapshot(x, z, fallbackOccupied, transitions),
                    new Cell(baseX + x, paddedMinY, baseZ + z));
            }
            skylight = new SkylightHeightSnapshot(heights, baseX, baseZ, size, size);
        }
        else _chunksWithCoveredAir.Remove(key);

        // Partial custom blocks are not full-cell solids for the sunlight flood.
        // Keep only the boundary indices needed to correct the one-cell halo.
        var boundaryPartialCustomIndices = new List<int>();
        if (lit && blockCellCount > 0)
        {
            for (int z = 0; z < 18; z++)
            for (int y = 0; y < 18; y++)
            for (int x = 0; x < 18; x++)
            {
                if (x is > 0 and < 17 && y is > 0 and < 17 && z is > 0 and < 17) continue;
                Cell boundaryCell = new(originX + x - 1, originY + y - 1, originZ + z - 1);
                if (!_voxels.TryGetValue(boundaryCell, out var block) ||
                    block.CustomShapeVoxels is not { Length: RayShapeData.VoxelCount } shape) continue;

                if (!customShapes.ContainsKey(block.Id))
                    customShapes.Add(block.Id, new BakedCustomShapeSnapshot(
                        shape,
                        block.CustomShapeMaterials is { Length: RayShapeData.VoxelCount } materials ? materials : null,
                        block.CustomShapeColorIds is { Length: > 0 } colorIds ? colorIds : null));
                boundaryCustomShapeCells.Add(new BlockCellSnapshot(boundaryCell, block.Id));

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
        BlockCellSnapshot[] boundaryCustomShapeSnapshot = boundaryCustomShapeCells.ToArray();
        string[] partialCustomShapeIdsSnapshot = partialCustomShapeIds.ToArray();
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
        bool rayProxyRenderingEnabled = _rayProxyRenderingEnabled && !_rayFallbackChunks.Contains(key);

        // Commit queue ownership only after every dispatcher-side snapshot has been
        // captured successfully. A snapshot exception must not leave a phantom active
        // job that blocks all later chunk admissions.
        var buildCancellation = CancellationTokenSource.CreateLinkedTokenSource(_renderShutdown.Token);
        var token = buildCancellation.Token;
        if (draft) _awaitingUpgrade.Add(key);
        if (farOnly) _farOnlyChunks.Add(key);
        else _farOnlyChunks.Remove(key);
        _chunkMeshesKnown.Add(key);
        _chunkMeshesRefused.Remove(key);
        ChunkLifecycleRecorder.Record("snapshot", (key.X, key.Y, key.Z),
            detail: $"blocks={blockCellCount}; micro={smallCellCount}; compressedRegions={compressedRegions.Length}; far={farOnly}; draft={draft}; atlas={_glUploadedAtlasRevision}");
        ReserveChunkBytes(key);
        _chunkBuildCancellations[key] = buildCancellation;
        Interlocked.Increment(ref _activeChunkBuildJobs);
        long version = _chunkBuildVersions.Advance(key);

        ChunkLifecycleRecorder.Record("build-start", (key.X, key.Y, key.Z), detail: $"version={version}");
        _ = Task.Run(async () =>
        {
            long queueStart = System.Diagnostics.Stopwatch.GetTimestamp();
            await _meshBuildGate.WaitAsync(token).ConfigureAwait(false);
            double queueWaitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - queueStart) *
                1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _performancePhases.RecordChunkMeshQueueWait(queueWaitMs);
            int concurrencyLevel = _cpuWorkerScheduler.WorkerStarted();
            int inputCellCount = 0;
            try
            {
                token.ThrowIfCancellationRequested();
                long meshBuildStart = System.Diagnostics.Stopwatch.GetTimestamp();
                long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                bool buildCompleted = false;
                try
                {
                    int rayFallbackVertexCount = 0;
                    long compressedCellCount = 0;
                    foreach (MicroVoxelRegionDescriptor descriptor in compressedRegions)
                    {
                        token.ThrowIfCancellationRequested();
                        long count = descriptor.CountOccupied(microChunkBounds);
                        compressedCellCount = compressedCellCount > long.MaxValue - count
                            ? long.MaxValue
                            : compressedCellCount + count;
                    }
                    long inputCellCountLong = (long)blockCellCount + smallCells.Length;
                    inputCellCountLong = inputCellCountLong > long.MaxValue - compressedCellCount
                        ? long.MaxValue
                        : inputCellCountLong + compressedCellCount;
                    inputCellCount = (int)Math.Min(int.MaxValue, inputCellCountLong);

                    // Expand immutable RLE spans into the per-cell arrays off the UI
                    // thread. The material IDs and custom-shape references were captured
                    // before queue ownership was committed, so this never reads live world state.
                    var cells = new BlockCellSnapshot[blockCellCount];
                    var customShapeCells = new List<BlockCellSnapshot>(boundaryCustomShapeSnapshot.Length);
                    int cellCount = 0;
                    foreach (ChunkBlockSpanSnapshot spanSnapshot in blockSpanSnapshots)
                    {
                        token.ThrowIfCancellationRequested();
                        RleVoxelSpan span = spanSnapshot.Span;
                        for (int y = span.StartY; y < span.StartY + span.Length; y++)
                        {
                            if ((cellCount & 255) == 0) token.ThrowIfCancellationRequested();
                            var cell = new Cell(span.X, y, span.Z);
                            cells[cellCount++] = new BlockCellSnapshot(cell, spanSnapshot.BlockId);
                            if (spanSnapshot.HasCustomShape)
                                customShapeCells.Add(new BlockCellSnapshot(cell, spanSnapshot.BlockId));
                        }
                    }
                    if (boundaryCustomShapeSnapshot.Length > 0)
                        customShapeCells.AddRange(boundaryCustomShapeSnapshot);
                    BlockCellSnapshot[] customShapeCellsSnapshot = customShapeCells.ToArray();

                    byte[] occupancy;
                    if (occupancyColumns.Length > 0)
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

                    byte[]? light = null;
                    ushort connectivity = ChunkVisibilityGraph.AllConnected;
                    // The occupancy halo is also used for meshing, but generating its
                    // RG8 light texture is unnecessary when AO, skylight, and block lights are off.
                    bool anyLight = lightSources.Length > 0 || useSunlightShading ||
                        (ambientOcclusion && occupancyColumns.Length > 0);
                    if (cells.Length > 0)
                        connectivity = ComputeChunkConnectivity(occupancy);
                    if (anyLight)
                    {
                        long lightingStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                        byte[] lightOccupancy = occupancy;
                        int padding = 0;
                        if (coveredAir)
                        {
                            padding = LightPadding;
                            lightOccupancy = BuildPaddedOccupancy(occupancy, originY, paddedMinY, paddedMaxY,
                                paddedColumns, token);
                        }

                        byte[]? sunLevels = null;
                        if (useSunlightShading)
                        {
                            long skylightStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                            sunLevels = BuildAmbientLightMap(lightOccupancy, skylight, originY, token, padding);
                            RecordLightingElapsed(ref _lastSkylightMapMs, ref _peakSkylightMapMs, skylightStartedAt);
                        }

                        long lightVolumeStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                        light = ChunkLightVolume.Build(lightOccupancy, sunLevels,
                            ToChunkLightSources(lightSources, originX, originY, originZ),
                            ambientOcclusion ? CornerShadeFactor : 1f, padding);
                        RecordLightingElapsed(ref _lastLightVolumeMs, ref _peakLightVolumeMs, lightVolumeStartedAt);
                        RecordLightingElapsed(ref _lastLightingPrepMs, ref _peakLightingPrepMs, lightingStartedAt);
                    }

                    if (farOnly)
                    {
                        IndexedChunkMesh farMesh = BuildFarOnlyMesh(key, cells, customShapes, smallCells,
                            compressedRegions, layerBasesSnapshot, materialLayerBasesSnapshot, token);
                        buildCompleted = true;
                        return farMesh with { Light = lit ? light : null };
                    }

                    var vertices = new List<PackedVoxelVertex>();
                    var assembler = new RayChunkAssembler();
                    var rayCells = new HashSet<int>();
                    var far = new FarChunkBuilder();

                    BlockCellSnapshot[] plainCells = Array.FindAll(cells,
                        entry => !customShapes.ContainsKey(entry.BlockId));
                    if (plainCells.Length > 0)
                        BuildPlainBlockVertices(key, plainCells, occupancy, layerBasesSnapshot,
                            greedyMeshing, faceCulling, vertices, far, token);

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
                            rayFallbackVertexCount += BuildCustomBlocks(key, bakedInstances, customShapes, occupancy, shapeAt,
                                layerBasesSnapshot, faceCulling, rayProxyRenderingEnabled,
                                vertices, assembler, rayCells, far, token);
                    }

                    AddMicroVoxels(assembler, key, smallCells, compressedRegions,
                        layerBasesSnapshot, materialLayerBasesSnapshot, occupancy, token);
                    // Rays end at cubes the mesh draws; ray shapes themselves are not stops.
                    RayChunkVolume? ray = assembler.IsEmpty ? null : assembler.Build((x, y, z) =>
                        IsChunkOccupied(occupancy, x, y, z) && !rayCells.Contains(x + 16 * (y + 16 * z)),
                        faceCulling ? (x, y, z) => IsChunkOccupied(occupancy, x, y, z) : null);
                    if (rayProxyRenderingEnabled)
                        ChunkLifecycleRecorder.Record(ray is null ? "ray-volume-empty" : "ray-volume-built",
                            (key.X, key.Y, key.Z), ray?.Cells.Count(cell => cell != 0) ?? 0,
                            ray?.Boxes.Length ?? 0,
                            $"shapes={ray?.Shapes.Length ?? 0}; rayCells={rayCells.Count}; meshVertices={vertices.Count}");
                    assembler.AddTo(far);
                    if (customShapes.Count > 0)
                        ThreeDBlockLog.Note("build", (key.X, key.Y, key.Z),
                            (greedyMeshing ? "greedy=on" : "greedy=off") +
                            (ray is null ? " no ray data" : " has ray data") + " (rayBlocks/quads)",
                            rayCells.Count, vertices.Count / 4);
                    FarChunk farChunk = far.Build();

                    IndexedChunkMesh indexedMesh = IndexedChunkMeshBuilder.BuildPacked(vertices, token)
                        with
                        {
                            Ray = ray, MeshOnly = !rayProxyRenderingEnabled, Light = light, Connectivity = connectivity,
                            Far = farChunk.IsEmpty ? null : farChunk,
                            RayFallbackVertexCount = rayFallbackVertexCount
                        };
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
                        Volatile.Write(ref _lastMeshBuildMs, meshBuildMs);
                        if (meshBuildMs > Volatile.Read(ref _peakMeshBuildMs)) Volatile.Write(ref _peakMeshBuildMs, meshBuildMs);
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
            Exception? failure = task.IsFaulted ? task.Exception?.GetBaseException() : null;
            string? error = failure is null ? null : $"{failure.GetType().Name}: {failure.Message}";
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
                    {
                        IndexedChunkMesh result = task.Result;
                        ChunkLifecycleRecorder.Record("mesh-built", (key.X, key.Y, key.Z),
                            result.VertexCount, result.IndexCount,
                            $"v={version}; mode={(rayProxyRenderingEnabled ? "ray" : "mesh")}; fallbackVtx={result.RayFallbackVertexCount}; empty={result.IsEmpty}; farOnly={result.FarOnly}; rayCells={result.Ray?.Cells.Count(cell => cell != 0) ?? 0}; rayShapes={result.Ray?.Shapes.Length ?? 0}; rayBoxes={result.Ray?.Boxes.Length ?? 0}; far={result.Far is not null}");
                        ApplyChunkBuildResult(key, version, result);
                    }
                    else if (task.IsCanceled && _chunkBuildVersions.IsCurrent(key, version))
                    {
                        // A cancelled job that still owns the current generation did
                        // not publish a mesh. Release its known marker so streaming can retry.
                        _chunkMeshesKnown.Remove(key);
                        ChunkLifecycleRecorder.Record("build-cancelled", (key.X, key.Y, key.Z), detail: $"version={version}");
                        _urgentChunkBuilds.Add(key);
                    }
                    else if (task.IsFaulted && _chunkBuildVersions.IsCurrent(key, version))
                    {
                        _chunkMeshesKnown.Remove(key);
                        SetChunkBytes(key, 0);
                        ChunkLifecycleRecorder.Record("build-failed", (key.X, key.Y, key.Z), detail: error ?? "unknown");
                        System.Diagnostics.Trace.WriteLine($"Chunk render failed for {key}: {failure}");
                        long now = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (_lastChunkFailureStatusTicks == 0 ||
                            now - _lastChunkFailureStatusTicks >= 3L * System.Diagnostics.Stopwatch.Frequency)
                        {
                            _lastChunkFailureStatusTicks = now;
                            ShowStatus("Chunk failed");
                        }
                    }

                    DrainUrgentChunkBuilds();
                    _chunkBuildQueueDirty = true;
                    if (_openGlAvailable && _renderChunksEnabled) ContinueChunkStreaming();
                }));
            }
            catch (InvalidOperationException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private ChunkOccupancyColumnSnapshot LightColumn(ChunkOccupancyColumnSnapshot column, Cell bottom) =>
        ChunkOccupancySnapshotBuilder.OpenPartial(column,
            column.FallbackOccupied && _voxels.TryGetValue(bottom, out var block) &&
                _materials.TryGetId(block.Id, out ushort id) ? id : (ushort)0,
            IsPartialShape);

    private bool IsPartialShape(ushort type) =>
        _materials.TryGetBlock(type, out var block) &&
        block?.CustomShapeVoxels is { Length: RayShapeData.VoxelCount } shape &&
        Array.IndexOf(shape, false) >= 0;

    private const int LightPadding = 7;
    /// <summary>Brightness of a solid cell next to lit air: sets how dark corners get.</summary>
    private const float CornerShadeFactor = 0.7f;
    private readonly HashSet<RenderChunkKey> _chunksWithCoveredAir = new();

    private static ushort ComputeChunkConnectivity(byte[] occupancy)
    {
        var opaque = new bool[4096];
        for (int z = 0, i = 0; z < 16; z++)
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++, i++)
            opaque[i] = occupancy[x + 1 + 18 * (y + 1 + 18 * (z + 1))] != 0;
        return ChunkVisibilityGraph.ComputeConnectivity(opaque);
    }

    private static byte[] BuildPaddedOccupancy(byte[] halo, int originY, int minY, int maxY,
        ChunkOccupancyColumnSnapshot[] columns, CancellationToken token)
    {
        const int size = RenderChunkSize + 2 + 2 * LightPadding;
        byte[] padded = ChunkOccupancySnapshotBuilder.Build(originY - LightPadding, minY, maxY, columns, token, size);
        // The inner halo already has partial shapes marked open.
        for (int z = 0; z < 18; z++)
        for (int y = 0; y < 18; y++)
            Array.Copy(halo, 18 * (y + 18 * z), padded,
                LightPadding + size * (y + LightPadding + size * (z + LightPadding)), 18);
        return padded;
    }

    private static ChunkLightSource[] ToChunkLightSources(BlockLightSource[] sources,
        int originX, int originY, int originZ) => Array.ConvertAll(sources, source => new ChunkLightSource(
            source.Cell.X - originX, source.Cell.Y - originY, source.Cell.Z - originZ, source.Range));

    // Chunks whose old mesh is still on the GPU while they wait for a rebuild.
    private readonly HashSet<RenderChunkKey> _chunkMeshesStale = new();
    // Known chunks the full GPU dropped at the smallest radius; see RetryRefusedChunks.
    private readonly HashSet<RenderChunkKey> _chunkMeshesRefused = new();

    /// <summary>Lets streaming try each refused chunk once more.</summary>
    private void RetryRefusedChunks()
    {
        if (_chunkMeshesRefused.Count == 0) return;
        _chunkMeshesKnown.ExceptWith(_chunkMeshesRefused);
        _chunkMeshesRefused.Clear();
        _chunkBuildQueueDirty = true;
    }

    /// <summary>Rebuilds every built chunk while the old meshes stay on screen.</summary>
    private void RemeshBuiltChunks()
    {
        ClearMeshCache();
        foreach (RenderChunkKey key in _chunkMeshesKnown.ToArray())
        {
            _chunkBuildVersions.Advance(key);
            _renderBackend.CancelPendingChunkUpload(key.X, key.Y, key.Z);
            CancelObsoleteChunkBuild(key);
        }
        _chunkMeshesStale.UnionWith(_chunkMeshesKnown);
        _chunkMeshesKnown.Clear();
        _rayFallbackChunks.Clear();
        _chunkMeshesRefused.Clear();
        _chunkBuildQueueDirty = true;
        UpdateChunkVisibility(true);
    }
}
