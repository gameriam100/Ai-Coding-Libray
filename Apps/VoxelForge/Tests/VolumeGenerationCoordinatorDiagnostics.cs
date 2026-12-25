namespace VoxelForge.Native;

internal static class VolumeGenerationCoordinatorDiagnostics
{
    public static void RunAll() => RunAllAsync().GetAwaiter().GetResult();

    private static async Task RunAllAsync()
    {
        await VerifyUniformVolumeStaysCompressedAsync();
        await VerifyRepeatedPatternStaysCompressedAsync();
        await VerifyHollowShellGenerationAsync();
        await VerifyProceduralMaskIsDeterministicAsync();
        await VerifyEmptyAndFullProceduralMasksCompressAsync();
        await VerifyInFlightByteBudgetAsync();
        await VerifyExternalAdmissionGateAsync();
        await VerifyWorkerLimitIsRespectedAsync();
        await VerifySupersededGenerationCannotPublishAsync();
        await VerifyInvalidRepeatedPatternRequestAsync();
        Console.WriteLine("PASS: bounded generation batches, byte backpressure, shared worker limits, deterministic output, and stale-result cancellation.");
    }

    private static async Task VerifyUniformVolumeStaysCompressedAsync()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var scheduler = CreateScheduler();
        var metrics = new VolumeGenerationMetrics();
        var request = new VolumeGenerationRequest(
            -2_000, 0, 0, 4_000, 100_000, 1,
            VolumeGenerationPattern.Solid, materialId: 17);
        var coordinator = new VolumeGenerationCoordinator();

        var batches = await CollectAsync(coordinator.GenerateAsync(
            request, lease, scheduler, metrics: metrics));

        Require(batches.Count == 1, "A uniform region must be emitted as one compressed batch.");
        Require(batches[0].Regions.Count == 1 && batches[0].Pages.Count == 0,
            "A large solid volume must not allocate materialized voxel pages.");
        Require(batches[0].Regions[0].Bounds.CellCount == 400_000_000L,
            "The compressed solid descriptor must retain the full logical volume.");
        Require(batches[0].Regions[0].TryGetMaterial(1_999, 99_999, 0, out ushort material) && material == 17,
            "The solid descriptor must preserve the requested material.");
        Require(batches[0].IsCurrent(lease), "A batch from the active generation must be current.");
        Require(metrics.Snapshot.CurrentInFlightBytes == 0,
            "Compressed descriptor batches must not reserve page-buffer memory.");
    }

    private static async Task VerifyRepeatedPatternStaysCompressedAsync()
    {
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        SetPatternCell(occupancy, materials, 0, 0, 0, 5);
        SetPatternCell(occupancy, materials, 1, 0, 0, 8);
        var template = new VolumeGenerationPatternTemplate(occupancy, materials);
        Array.Clear(occupancy);
        Array.Clear(materials);

        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var coordinator = new VolumeGenerationCoordinator();
        var request = new VolumeGenerationRequest(
            -16, 0, 0, 64, 32, 16,
            VolumeGenerationPattern.RepeatedCustomShape, materialId: 1);

        var batches = await CollectAsync(coordinator.GenerateAsync(
            request, lease, CreateScheduler(), repeatedPattern: template));

        Require(batches.Count == 1 && batches[0].Regions.Count == 1 && batches[0].Pages.Count == 0,
            "Repeated custom shapes must be represented by one compressed descriptor.");
        MicroVoxelRegionDescriptor repeated = batches[0].Regions[0];
        Require(repeated.TryGetMaterial(-16, 0, 0, out ushort first) && first == 5,
            "Repeated generation must preserve the first template material.");
        Require(repeated.TryGetMaterial(-15, 0, 0, out ushort second) && second == 8,
            "Repeated generation must preserve adjacent template material IDs.");
        Require(repeated.TryGetMaterial(0, 0, 0, out ushort repeatedFirst) && repeatedFirst == 5,
            "Repeated template lookup must wrap at the 16-cell period.");
        Require(batches[0].PayloadBytes == 8_704,
            "A repeated descriptor must report its 512-byte bitset plus 8,192-byte material template.");
    }

    private static async Task VerifyHollowShellGenerationAsync()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var metrics = new VolumeGenerationMetrics();
        var options = new VolumeGenerationOptions(pagesPerBatch: 2, maxInFlightBytes: 34_816);
        var request = new VolumeGenerationRequest(
            -2, -2, -2, 4, 4, 4,
            VolumeGenerationPattern.HollowShell, materialId: 3);
        var batches = await CollectAsync(new VolumeGenerationCoordinator().GenerateAsync(
            request, lease, CreateScheduler(), options, metrics: metrics));

        int occupied = batches.SelectMany(batch => batch.Pages).Sum(page => page.OccupiedCount);
        Require(occupied == 56, "A 4³ one-cell hollow shell must contain 56 occupied boundary cells.");
        Require(batches.Sum(batch => batch.ProcessedPageCount) == 8,
            "A 4³ region starting at -2 on each axis must cross three page seams and process eight pages.");
        VolumeGenerationPage[] generatedPages = batches.SelectMany(batch => batch.Pages).ToArray();
        Require(generatedPages.Length == 8 &&
                generatedPages.Any(page => page.PageX == -1 && page.PageY == -1 && page.PageZ == -1) &&
                generatedPages.Any(page => page.PageX == 0 && page.PageY == 0 && page.PageZ == 0),
            "Negative and nonnegative global coordinates must map to their correct signed page coordinates.");
        Require(batches.All(batch => batch.PayloadBytes <= options.MaximumBatchPayloadBytes),
            "No hollow-shell batch may exceed the configured page-batch byte ceiling.");
        Require(metrics.Snapshot.CurrentInFlightBytes == 0,
            "All page-batch reservations must be released after full consumption.");
    }

    private static async Task VerifyProceduralMaskIsDeterministicAsync()
    {
        var request = new VolumeGenerationRequest(
            -17, 0, 0, 32, 16, 16,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 19,
            seed: 4312,
            occupancyEstimateBasisPoints: 5_000);
        var options = new VolumeGenerationOptions(pagesPerBatch: 1, maxInFlightBytes: 8_704);

        (ulong signatureA, long countA) = await GenerateSignatureAsync(request, options);
        (ulong signatureB, long countB) = await GenerateSignatureAsync(request, options);

        Require(signatureA == signatureB && countA == countB,
            "A procedural mask must produce byte-identical pages for the same seed and bounds.");
        Require(countA > 0 && countA < request.Width * request.Height * request.Depth,
            "A 50% procedural mask must contain both occupied and empty positions.");
    }

    private static async Task VerifyEmptyAndFullProceduralMasksCompressAsync()
    {
        var coordinator = new VolumeGenerationCoordinator();
        var emptyRequest = new VolumeGenerationRequest(
            0, 0, 0, 256, 128, 64,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 2,
            seed: 1,
            occupancyEstimateBasisPoints: 0);
        var emptyGate = new VolumeGenerationGate();
        VolumeGenerationLease emptyLease = emptyGate.BeginGeneration();
        var emptyMetrics = new VolumeGenerationMetrics();
        var emptyBatches = await CollectAsync(coordinator.GenerateAsync(
            emptyRequest, emptyLease, CreateScheduler(), metrics: emptyMetrics));

        Require(emptyBatches.Count == 0 && emptyMetrics.Snapshot.ProcessedPages == 0,
            "A zero-occupancy procedural mask must complete as empty without visiting or allocating pages.");

        var fullRequest = new VolumeGenerationRequest(
            0, 0, 0, 256, 128, 64,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 6,
            seed: 1,
            occupancyEstimateBasisPoints: VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints);
        var fullGate = new VolumeGenerationGate();
        VolumeGenerationLease fullLease = fullGate.BeginGeneration();
        var fullMetrics = new VolumeGenerationMetrics();
        var fullBatches = await CollectAsync(coordinator.GenerateAsync(
            fullRequest, fullLease, CreateScheduler(), metrics: fullMetrics));

        Require(fullBatches.Count == 1 && fullBatches[0].Regions.Count == 1 &&
                fullBatches[0].Pages.Count == 0,
            "A 100%-occupied procedural mask must collapse to one uniform descriptor.");
        Require(fullBatches[0].Regions[0].Bounds.CellCount == 2_097_152L,
            "A compressed full mask must preserve the complete logical extent.");
        Require(fullMetrics.Snapshot.ProcessedPages == 0,
            "A full procedural mask must not materialize pages.");
    }

    private static async Task VerifyInFlightByteBudgetAsync()
    {
        var request = new VolumeGenerationRequest(
            0, 0, 0, 64, 32, 16,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 2,
            seed: 55,
            occupancyEstimateBasisPoints: 7_500);
        var options = new VolumeGenerationOptions(pagesPerBatch: 1, maxInFlightBytes: 8_704);
        var metrics = new VolumeGenerationMetrics();
        var coordinator = new VolumeGenerationCoordinator();
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();

        int batches = 0;
        await foreach (VolumeGenerationBatch batch in coordinator.GenerateAsync(
            request, lease, CreateScheduler(), options, metrics: metrics))
        {
            Require(batch.PayloadBytes <= options.MaximumBatchPayloadBytes,
                "A single generated batch exceeded its reserved payload.");
            batches++;
            await Task.Delay(1);
        }

        VolumeGenerationMetricsSnapshot snapshot = metrics.Snapshot;
        Require(batches > 1, "The byte-budget test must stream multiple batches.");
        Require(snapshot.PeakInFlightBytes <= options.MaxInFlightBytes,
            "Generated page buffers exceeded the configured in-flight byte ceiling.");
        Require(snapshot.CurrentInFlightBytes == 0,
            "The in-flight byte counter must return to zero after full consumption.");
    }

    private static async Task VerifyExternalAdmissionGateAsync()
    {
        var request = new VolumeGenerationRequest(
            0, 0, 0, 32, 16, 16,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 4,
            seed: 81,
            occupancyEstimateBasisPoints: 5_000);
        var options = new VolumeGenerationOptions(pagesPerBatch: 1, maxInFlightBytes: 8_704);
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var scheduler = CreateScheduler();
        var metrics = new VolumeGenerationMetrics();
        int admission = 0;
        var admissionChecked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<List<VolumeGenerationBatch>> generation = CollectAsync(
            new VolumeGenerationCoordinator().GenerateAsync(
                request,
                lease,
                scheduler,
                options,
                metrics: metrics,
                canAdmitBatch: () =>
                {
                    admissionChecked.TrySetResult(true);
                    return Volatile.Read(ref admission) != 0;
                }));

        await admissionChecked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(!generation.IsCompleted,
            "Generation must pause while the external admission predicate denies new batches.");
        Require(metrics.Snapshot.CurrentInFlightBytes == 0 &&
                metrics.Snapshot.PeakInFlightBytes == 0 &&
                scheduler.ActiveWorkers == 0,
            "A paused generator must not reserve batch memory or consume a CPU worker slot.");

        Volatile.Write(ref admission, 1);
        List<VolumeGenerationBatch> batches = await generation;
        Require(batches.Count > 0 && metrics.Snapshot.ProcessedPages > 0,
            "Generation must resume after external memory/scene admission is restored.");
    }

    private static async Task VerifyWorkerLimitIsRespectedAsync()
    {
        var scheduler = CreateScheduler(maxWorkers: 4);
        scheduler.SetFixedLimit(1);
        var request = new VolumeGenerationRequest(
            0, 0, 0, 128, 128, 64,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 4,
            seed: 7,
            occupancyEstimateBasisPoints: 4_000);
        var options = new VolumeGenerationOptions(pagesPerBatch: 1, maxInFlightBytes: 8_704);
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var metrics = new VolumeGenerationMetrics();

        await foreach (VolumeGenerationBatch _ in new VolumeGenerationCoordinator().GenerateAsync(
            request, lease, scheduler, options, metrics: metrics))
        {
        }

        Require(scheduler.PeakActiveWorkers <= 1,
            "Generation workers must obey the shared adaptive CPU worker limit.");
        Require(scheduler.ActiveWorkers == 0,
            "Generation workers must always release their shared scheduler slots.");
        Require(metrics.Snapshot.WorkerBatches > 0 &&
                metrics.Snapshot.WorkerInputCells == metrics.Snapshot.ProcessedPages * MicroVoxelRegionStore.PageCellCount &&
                metrics.Snapshot.WorkerAllocatedBytes > 0 &&
                metrics.Snapshot.PeakWorkerConcurrency <= 1,
            "Generation timing, allocation, input-cell, and concurrency metrics must be recorded separately.");
    }

    private static async Task VerifySupersededGenerationCannotPublishAsync()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease oldLease = gate.BeginGeneration();
        var scheduler = CreateScheduler();
        var request = new VolumeGenerationRequest(
            0, 0, 0, 512, 256, 64,
            VolumeGenerationPattern.ProceduralMask,
            materialId: 1,
            seed: 12,
            occupancyEstimateBasisPoints: 6_000);
        var options = new VolumeGenerationOptions(pagesPerBatch: 2, maxInFlightBytes: 17_408);
        var metrics = new VolumeGenerationMetrics();
        var enumerator = new VolumeGenerationCoordinator().GenerateAsync(
            request, oldLease, scheduler, options, metrics: metrics).GetAsyncEnumerator();

        try
        {
            Require(await enumerator.MoveNextAsync(),
                "The first generation must publish at least one bounded batch.");
            VolumeGenerationBatch alreadyDelivered = enumerator.Current;
            Require(alreadyDelivered.IsCurrent(oldLease),
                "The first delivered batch must belong to the current generation.");

            VolumeGenerationLease newLease = gate.BeginGeneration();
            Require(!alreadyDelivered.IsCurrent(oldLease),
                "A batch delivered before supersession must no longer be authorized for world publication.");
            Require(newLease.IsCurrent && newLease.GenerationId > oldLease.GenerationId,
                "Starting a new request must advance the generation ID.");

            await ExpectAsync<OperationCanceledException>(
                async () => await enumerator.MoveNextAsync(),
                "A superseded generation must not publish a later batch.");
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        Require(scheduler.ActiveWorkers == 0,
            "Superseded generation workers must release all shared CPU slots.");
        Require(metrics.Snapshot.CurrentInFlightBytes == 0,
            "Superseded generation must release queued and consumer-held batch reservations.");
    }

    private static async Task VerifyInvalidRepeatedPatternRequestAsync()
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var request = new VolumeGenerationRequest(
            0, 0, 0, 16, 16, 16,
            VolumeGenerationPattern.RepeatedCustomShape, materialId: 1);
        var enumerator = new VolumeGenerationCoordinator().GenerateAsync(
            request, lease, CreateScheduler()).GetAsyncEnumerator();

        try
        {
            await ExpectAsync<ArgumentNullException>(
                async () => await enumerator.MoveNextAsync(),
                "Repeated-custom-shape generation must require an immutable template.");
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    private static async Task<(ulong Signature, long OccupiedCount)> GenerateSignatureAsync(
        VolumeGenerationRequest request,
        VolumeGenerationOptions options)
    {
        var gate = new VolumeGenerationGate();
        VolumeGenerationLease lease = gate.BeginGeneration();
        var metrics = new VolumeGenerationMetrics();
        ulong signature = 0;
        long occupied = 0;

        await foreach (VolumeGenerationBatch batch in new VolumeGenerationCoordinator().GenerateAsync(
            request, lease, CreateScheduler(), options, metrics: metrics))
        {
            foreach (VolumeGenerationPage page in batch.Pages)
            {
                occupied += page.OccupiedCount;
                ulong pageHash = HashPage(page);
                signature ^= pageHash;
            }
        }

        Require(metrics.Snapshot.CurrentInFlightBytes == 0,
            "Deterministic generation runs must release their reservations.");
        return (signature, occupied);
    }

    private static ulong HashPage(VolumeGenerationPage page)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            hash = (hash ^ (uint)page.PageX) * 1099511628211UL;
            hash = (hash ^ (uint)page.PageY) * 1099511628211UL;
            hash = (hash ^ (uint)page.PageZ) * 1099511628211UL;
            foreach (ulong word in page.Occupancy.Span)
                hash = (hash ^ word) * 1099511628211UL;
            foreach (ushort material in page.Materials.Span)
                hash = (hash ^ material) * 1099511628211UL;
            return hash;
        }
    }

    private static CpuWorkerScheduler CreateScheduler(int maxWorkers = 2)
    {
        var profile = new CpuHardwareProfile(
            "VoxelForge diagnostics",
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

    private static async Task ExpectAsync<TException>(
        Func<Task> action,
        string message)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static async Task<List<VolumeGenerationBatch>> CollectAsync(
        IAsyncEnumerable<VolumeGenerationBatch> batches)
    {
        var result = new List<VolumeGenerationBatch>();
        await foreach (VolumeGenerationBatch batch in batches)
            result.Add(batch);
        return result;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
