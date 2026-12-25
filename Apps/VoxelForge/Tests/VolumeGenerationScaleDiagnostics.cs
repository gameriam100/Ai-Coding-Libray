using System.Diagnostics;

namespace VoxelForge.Native;

/// <summary>
/// Large logical-volume acceptance checks. These deliberately exercise compressed
/// descriptors and bounded streams; they never allocate a dense 400-million-cell array.
/// </summary>
internal static class VolumeGenerationScaleDiagnostics
{
    private const long StressLogicalPositions = 400_000_000L;
    private static readonly MicroVoxelRegionBounds StressBounds =
        new(0, 0, 0, 3_999, 99_999, 0);

    private readonly record struct StoreMeasurement(
        MicroVoxelRegionStore Store,
        long AllocatedBytes,
        long RetainedHeapDeltaBytes,
        double ElapsedMilliseconds);

    public static void RunAll() => RunAllAsync().GetAwaiter().GetResult();

    private static async Task RunAllAsync()
    {
        await Verify400MillionPositionRepresentationsAsync();
        Verify400MillionPositionCopyOnWrite();
        await VerifyBoundedSparseStreamingAsync();
        Console.WriteLine("PASS: 400-million-position compressed scenarios, bounded sparse streaming, memory accounting, and scale telemetry.");
    }

    private static async Task Verify400MillionPositionRepresentationsAsync()
    {
        var emptyRequest = new VolumeGenerationRequest(
            StressBounds.MinX, StressBounds.MinY, StressBounds.MinZ,
            4_000, 100_000, 1,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 1,
            seed: 17,
            occupancyEstimateBasisPoints: 0);
        var emptyMetrics = new VolumeGenerationMetrics();
        var emptyGate = new VolumeGenerationGate();
        int emptyBatchCount = 0;
        await foreach (VolumeGenerationBatch _ in new VolumeGenerationCoordinator().GenerateAsync(
            emptyRequest, emptyGate.BeginGeneration(), CreateScheduler(), metrics: emptyMetrics))
            emptyBatchCount++;

        Require(emptyBatchCount == 0 &&
                emptyMetrics.Snapshot.ProcessedPages == 0 &&
                emptyMetrics.Snapshot.CurrentInFlightBytes == 0,
            "An empty 400-million-position request must finish without page traversal, batches, or reserved memory.");

        StoreMeasurement emptyStore = MeasureStore(_ => { });
        Require(emptyStore.Store.OccupiedCount == 0 && emptyStore.Store.RegionCount == 0,
            "An empty world store must retain no descriptor.");

        var solidRequest = new VolumeGenerationRequest(
            StressBounds.MinX, StressBounds.MinY, StressBounds.MinZ,
            4_000, 100_000, 1,
            VolumeGenerationPattern.Solid, materialId: 17);
        var solidMetrics = new VolumeGenerationMetrics();
        var solidGate = new VolumeGenerationGate();
        VolumeGenerationBatch? solidBatch = null;
        await foreach (VolumeGenerationBatch batch in new VolumeGenerationCoordinator().GenerateAsync(
            solidRequest, solidGate.BeginGeneration(), CreateScheduler(), metrics: solidMetrics))
            solidBatch = batch;

        VolumeGenerationBatch completedSolidBatch = solidBatch ??
            throw new InvalidOperationException("A solid request must publish its compressed descriptor.");
        Require(completedSolidBatch.Regions.Count == 1 &&
                completedSolidBatch.Pages.Count == 0 &&
                completedSolidBatch.Regions[0].Bounds.CellCount == StressLogicalPositions &&
                solidMetrics.Snapshot.ProcessedPages == 0 &&
                solidMetrics.Snapshot.CurrentInFlightBytes == 0,
            "A solid 400-million-position request must remain one compressed descriptor, not allocate pages.");
        Require(completedSolidBatch.Regions[0].TryGetMaterial(3_999, 99_999, 0, out ushort solidMaterial) &&
                solidMaterial == 17,
            "The final coordinate of a large solid descriptor must retain its material.");

        StoreMeasurement solidStore = MeasureStore(store => store.AddUniform(StressBounds, 17));
        Require(solidStore.Store.RegionCount == 1 &&
                solidStore.Store.OccupiedCount == StressLogicalPositions,
            "The world store must account for a 400-million-position uniform descriptor exactly.");

        // Two occupied positions in each 16³ template yield a sparse repeated volume
        // without a per-position loop or dense page allocation.
        var sparseOccupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var sparseMaterials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        SetPatternCell(sparseOccupancy, sparseMaterials, 0, 0, 0, 3);
        SetPatternCell(sparseOccupancy, sparseMaterials, 8, 9, 0, 4);
        var sparseTemplate = new VolumeGenerationPatternTemplate(sparseOccupancy, sparseMaterials);
        var sparseRequest = new VolumeGenerationRequest(
            StressBounds.MinX, StressBounds.MinY, StressBounds.MinZ,
            4_000, 100_000, 1,
            VolumeGenerationPattern.RepeatedCustomShape, materialId: 1);
        var sparseGate = new VolumeGenerationGate();
        VolumeGenerationBatch? sparseBatch = null;
        await foreach (VolumeGenerationBatch batch in new VolumeGenerationCoordinator().GenerateAsync(
            sparseRequest, sparseGate.BeginGeneration(), CreateScheduler(), repeatedPattern: sparseTemplate))
            sparseBatch = batch;

        const long sparseExpectedOccupied = 3_125_000L;
        VolumeGenerationBatch completedSparseBatch = sparseBatch ??
            throw new InvalidOperationException("The sparse repeated request must publish its descriptor.");
        Require(completedSparseBatch.Regions.Count == 1 &&
                completedSparseBatch.Pages.Count == 0 &&
                completedSparseBatch.Regions[0].Bounds.CellCount == StressLogicalPositions &&
                completedSparseBatch.Regions[0].CountOccupied(StressBounds) == sparseExpectedOccupied,
            "A sparse 400-million-position repeated pattern must retain exact occupancy in one descriptor.");
        Require(completedSparseBatch.Regions[0].TryGetMaterial(160, 160, 0, out ushort sparseA) && sparseA == 3 &&
                completedSparseBatch.Regions[0].TryGetMaterial(168, 169, 0, out ushort sparseB) && sparseB == 4 &&
                !completedSparseBatch.Regions[0].TryGetMaterial(161, 160, 0, out _),
            "Large repeated patterns must preserve occupied/empty sample positions and their material identities.");

        StoreMeasurement sparseStore = MeasureStore(store =>
            store.AddRepeated(StressBounds, 0, 0, 0, sparseOccupancy, sparseMaterials));
        Require(sparseStore.Store.RegionCount == 1 &&
                sparseStore.Store.OccupiedCount == sparseExpectedOccupied,
            "Sparse repeated storage must account for occupied cells without allocating the dense extent.");

        // Every template position is occupied and the z=0 slice contains 256
        // distinct materials. The descriptor remains bounded to one copied 16³
        // template even though it represents 400 million logical positions.
        var diverseOccupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        Array.Fill(diverseOccupancy, ulong.MaxValue);
        var diverseMaterials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
        for (int x = 0; x < 16; x++)
            diverseMaterials[(y * 16 + z) * 16 + x] = (ushort)(y * 16 + x + 1);

        var diverseTemplate = new VolumeGenerationPatternTemplate(diverseOccupancy, diverseMaterials);
        StoreMeasurement diverseStore = MeasureStore(store =>
            store.AddRepeated(StressBounds, 0, 0, 0, diverseOccupancy, diverseMaterials));
        Require(diverseStore.Store.OccupiedCount == StressLogicalPositions &&
                diverseStore.Store.RegionCount == 1,
            "A high-material-diversity repeated region must preserve its complete 400-million-cell logical extent.");

        HashSet<ushort> distinctMaterials = new();
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
        {
            Require(diverseStore.Store.TryGetMaterial(x, y, 0, out ushort material),
                "The dense repeated template must expose each queried slice cell.");
            distinctMaterials.Add(material);
        }
        Require(distinctMaterials.Count == 256 && distinctMaterials.Min() == 1 && distinctMaterials.Max() == 256,
            "The repeated descriptor must preserve all 256 material IDs on its represented slice.");

        var diverseRequest = new VolumeGenerationRequest(
            StressBounds.MinX, StressBounds.MinY, StressBounds.MinZ,
            4_000, 100_000, 1,
            VolumeGenerationPattern.RepeatedCustomShape, materialId: 1);
        var diverseGate = new VolumeGenerationGate();
        VolumeGenerationBatch? diverseBatch = null;
        await foreach (VolumeGenerationBatch batch in new VolumeGenerationCoordinator().GenerateAsync(
            diverseRequest, diverseGate.BeginGeneration(), CreateScheduler(), repeatedPattern: diverseTemplate))
            diverseBatch = batch;
        VolumeGenerationBatch completedDiverseBatch = diverseBatch ??
            throw new InvalidOperationException("The high-diversity repeated request must publish its descriptor.");
        Require(completedDiverseBatch.Regions.Count == 1 &&
                completedDiverseBatch.Pages.Count == 0 &&
                completedDiverseBatch.Regions[0].CountOccupied(StressBounds) == StressLogicalPositions,
            "High-diversity repeated generation must stay compressed and must not materialize 400 million cells.");

        AssertBoundedStoreMemory("empty", emptyStore);
        AssertBoundedStoreMemory("uniform", solidStore);
        AssertBoundedStoreMemory("sparse repeated", sparseStore);
        AssertBoundedStoreMemory("256-material repeated", diverseStore);

        Console.WriteLine(
            $"SCALE 400M: empty {emptyStore.AllocatedBytes:N0} B allocated/{emptyStore.RetainedHeapDeltaBytes:N0} B retained/{emptyStore.ElapsedMilliseconds:N2} ms; " +
            $"uniform {solidStore.AllocatedBytes:N0}/{solidStore.RetainedHeapDeltaBytes:N0} B/{solidStore.ElapsedMilliseconds:N2} ms; " +
            $"sparse repeated {sparseStore.AllocatedBytes:N0}/{sparseStore.RetainedHeapDeltaBytes:N0} B/{sparseStore.ElapsedMilliseconds:N2} ms; " +
            $"256-material repeated {diverseStore.AllocatedBytes:N0}/{diverseStore.RetainedHeapDeltaBytes:N0} B/{diverseStore.ElapsedMilliseconds:N2} ms " +
            "(allocated/retained/descriptor insertion).");
    }

    private static void Verify400MillionPositionCopyOnWrite()
    {
        StoreMeasurement measurement = MeasureStore(store => store.AddUniform(StressBounds, 7));
        MicroVoxelRegionStore store = measurement.Store;
        Require(store.OccupiedCount == StressLogicalPositions,
            "The copy-on-write stress fixture must begin with exactly 400 million occupied positions.");

        // The requested 16³ page intersects only 16×16×1 cells of this thin volume.
        MicroVoxelPageMaterialization? page = store.MaterializePage(125, 3_125, 0);
        Require(page is not null && page.Count == 256,
            "Editing a page inside the large thin region must materialize only its 256 intersecting cells.");
        Require(store.RegionCount <= 6 && store.OccupiedCount + page!.Count == StressLogicalPositions,
            "Copy-on-write must split the large descriptor into at most six disjoint slabs without losing cells.");

        IReadOnlyList<MicroVoxelRegionDescriptor> remaining = store.CaptureDescriptors();
        for (int i = 0; i < remaining.Count; i++)
        for (int j = i + 1; j < remaining.Count; j++)
            Require(!remaining[i].Bounds.Intersects(remaining[j].Bounds),
                "Large copy-on-write remainder descriptors must remain pairwise disjoint.");

        page.Occupancy[0] &= ~1UL;
        page.Materials[0] = 0;
        int materializedOccupied = 0;
        foreach (ulong word in page.Occupancy)
            materializedOccupied = checked(materializedOccupied + System.Numerics.BitOperations.PopCount(word));

        Require(materializedOccupied == 255 &&
                store.OccupiedCount + materializedOccupied == StressLogicalPositions - 1,
            "Editing one materialized cell must update the page payload without restoring it into the compressed store.");
        Require(store.TryGetMaterial(2_016, 50_000, 0, out ushort untouched) && untouched == 7,
            "An untouched neighboring page must remain queryable after a large-region page edit.");

        Console.WriteLine(
            $"SCALE COW: materialized 256 cells, edited 1, retained {store.RegionCount} disjoint descriptors, " +
            $"preserved {StressLogicalPositions - 1:N0} occupied positions.");
    }

    private static async Task VerifyBoundedSparseStreamingAsync()
    {
        var request = new VolumeGenerationRequest(
            -17, 0, -31,
            256, 256, 64,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 23,
            seed: 7_319,
            occupancyEstimateBasisPoints: 75);
        var options = new VolumeGenerationOptions(
            pagesPerBatch: 4,
            maxInFlightBytes: 4L * VolumeGenerationPreflight.PayloadBytesPerPage);
        var scheduler = CreateScheduler(maxWorkers: 2);
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var metrics = new VolumeGenerationMetrics();
        var timer = Stopwatch.StartNew();

        long receivedPayloadBytes = 0;
        long occupiedCells = 0;
        long receivedPages = 0;
        int receivedBatches = 0;
        double maximumConsumerSliceMilliseconds = 0;
        await foreach (VolumeGenerationBatch batch in new VolumeGenerationCoordinator().GenerateAsync(
            request, lease, scheduler, options, metrics: metrics))
        {
            var consumerTimer = Stopwatch.StartNew();
            receivedBatches++;
            receivedPages += batch.ProcessedPageCount;
            receivedPayloadBytes = checked(receivedPayloadBytes + batch.PayloadBytes);
            foreach (VolumeGenerationPage page in batch.Pages)
                occupiedCells = checked(occupiedCells + page.OccupiedCount);
            consumerTimer.Stop();
            maximumConsumerSliceMilliseconds = Math.Max(
                maximumConsumerSliceMilliseconds,
                consumerTimer.Elapsed.TotalMilliseconds);

            Require(batch.PayloadBytes <= options.MaximumBatchPayloadBytes,
                "A sparse streaming batch must not exceed the configured maximum payload.");
        }
        timer.Stop();

        VolumeGenerationMetricsSnapshot snapshot = metrics.Snapshot;
        VolumeGenerationEstimate estimate = VolumeGenerationPreflight.Estimate(request);
        Require(receivedPages == estimate.BoundingPageCount &&
                snapshot.ProcessedPages == estimate.BoundingPageCount &&
                receivedBatches > 1,
            "The sparse stream must visit every bounded page and produce multiple batches.");
        Require(snapshot.PeakInFlightBytes <= options.MaxInFlightBytes &&
                snapshot.CurrentInFlightBytes == 0,
            "The sparse stream must enforce its byte high-water mark and release all reservations.");
        Require(snapshot.WorkerInputCells == receivedPages * MicroVoxelRegionStore.PageCellCount &&
                snapshot.WorkerAllocatedBytes > 0 &&
                snapshot.WorkerBatches > 0 &&
                snapshot.PeakWorkerConcurrency <= 2,
            "The stress stream must report worker input, allocations, batches, and bounded concurrency.");
        Require(occupiedCells > 0 && receivedPayloadBytes == snapshot.PayloadBytes,
            "The sparse stream must publish non-empty page payloads and match the generation byte counter.");
        Require(scheduler.ActiveWorkers == 0,
            "All shared CPU worker slots must be released after large sparse streaming.");

        double elapsedSeconds = Math.Max(timer.Elapsed.TotalSeconds, 0.000_001);
        double pagesPerSecond = receivedPages / elapsedSeconds;
        double inputCellsPerSecond = snapshot.WorkerInputCells / elapsedSeconds;
        double allocatedBytesPerMillionInputCells =
            snapshot.WorkerAllocatedBytes * 1_000_000.0 / Math.Max(1, snapshot.WorkerInputCells);

        Console.WriteLine(
            $"SCALE STREAM: {receivedPages:N0} pages / {snapshot.WorkerInputCells:N0} input cells / " +
            $"{occupiedCells:N0} occupied cells in {timer.Elapsed.TotalSeconds:N2} s; " +
            $"{pagesPerSecond:N0} pages/s, {inputCellsPerSecond:N0} cells/s, " +
            $"{allocatedBytesPerMillionInputCells:N0} worker-allocated B/M input cells; " +
            $"peak queued {snapshot.PeakInFlightBytes:N0}/{options.MaxInFlightBytes:N0} B, " +
            $"max consumer slice {maximumConsumerSliceMilliseconds:N2} ms.");
    }

    private static StoreMeasurement MeasureStore(Action<MicroVoxelRegionStore> populate)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();
        var store = new MicroVoxelRegionStore();
        populate(store);
        stopwatch.Stop();
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        long retainedHeapDelta = Math.Max(0, GC.GetTotalMemory(forceFullCollection: true) - heapBefore);
        GC.KeepAlive(store);

        return new StoreMeasurement(
            store,
            allocatedBytes,
            retainedHeapDelta,
            stopwatch.Elapsed.TotalMilliseconds);
    }

    private static void AssertBoundedStoreMemory(string scenario, StoreMeasurement measurement)
    {
        const long maximumAllocationBytes = 512 * 1024;
        const long maximumRetainedDeltaBytes = 2 * 1024 * 1024;
        Require(measurement.AllocatedBytes <= maximumAllocationBytes &&
                measurement.RetainedHeapDeltaBytes <= maximumRetainedDeltaBytes,
            $"The {scenario} 400-million-position representation must remain bounded to descriptor-sized managed memory.");
    }

    private static CpuWorkerScheduler CreateScheduler(int maxWorkers = 2)
    {
        var profile = new CpuHardwareProfile(
            "VoxelForge scale diagnostics",
            "test",
            "x64",
            "x64",
            LogicalProcessorCount: 8,
            TotalPhysicalMemoryBytes: 16L * 1024L * 1024L * 1024L,
            RuntimeMemoryBudgetBytes: 16L * 1024L * 1024L * 1024L,
            RecommendedMeshWorkers: Math.Clamp(maxWorkers, 1, 4),
            SimdSummary: "test");
        return new CpuWorkerScheduler(profile);
    }

    private static void SetPatternCell(
        ulong[] occupancy,
        ushort[] materials,
        int x,
        int y,
        int z,
        ushort material)
    {
        int index = (y * 16 + z) * 16 + x;
        occupancy[index >> 6] |= 1UL << (index & 63);
        materials[index] = material;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
