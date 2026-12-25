using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace VoxelForge.Native;

/// <summary>
/// Owns one generation ID at a time. Starting a new request cancels the previous
/// lease, so workers can cheaply reject stale work before publishing each batch.
/// </summary>
internal sealed class VolumeGenerationGate
{
    private readonly object _sync = new();
    private long _nextId;
    private long _currentId;
    private CancellationTokenSource? _currentCancellation;

    public VolumeGenerationLease BeginGeneration()
    {
        lock (_sync)
        {
            long nextId = checked(_nextId + 1);
            _currentCancellation?.Cancel();
            _currentCancellation?.Dispose();

            var cancellation = new CancellationTokenSource();
            _nextId = nextId;
            _currentId = nextId;
            _currentCancellation = cancellation;
            return new VolumeGenerationLease(this, nextId, cancellation.Token);
        }
    }

    public void CancelCurrent()
    {
        lock (_sync)
            _currentCancellation?.Cancel();
    }

    public bool IsCurrent(long generationId)
    {
        lock (_sync)
            return generationId == _currentId &&
                   _currentCancellation is { IsCancellationRequested: false };
    }

    internal bool Cancel(VolumeGenerationLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_sync)
        {
            if (lease.GenerationId != _currentId || _currentCancellation is null)
                return false;
            _currentCancellation.Cancel();
            return true;
        }
    }
}

internal sealed class VolumeGenerationLease
{
    private readonly VolumeGenerationGate _gate;

    internal VolumeGenerationLease(
        VolumeGenerationGate gate,
        long generationId,
        CancellationToken cancellationToken)
    {
        _gate = gate;
        GenerationId = generationId;
        CancellationToken = cancellationToken;
    }

    public long GenerationId { get; }
    public CancellationToken CancellationToken { get; }
    public bool IsCurrent => _gate.IsCurrent(GenerationId);
    public bool Cancel() => _gate.Cancel(this);
}

/// <summary>Immutable copied template for one repeated 16³ custom shape.</summary>
internal sealed class VolumeGenerationPatternTemplate
{
    private readonly ulong[] _occupancy;
    private readonly ushort[] _materials;

    public ReadOnlyMemory<ulong> OccupancyWords => _occupancy;
    public ReadOnlyMemory<ushort> Materials => _materials;

    public VolumeGenerationPatternTemplate(
        ReadOnlySpan<ulong> occupancy,
        ReadOnlySpan<ushort> materials)
    {
        if (occupancy.Length != MicroVoxelRegionDescriptor.PatternWordCount)
            throw new ArgumentException("A repeated pattern must contain exactly 64 occupancy words.", nameof(occupancy));
        if (materials.Length != MicroVoxelRegionDescriptor.PatternCellCount)
            throw new ArgumentException("A repeated pattern must contain exactly 4,096 material entries.", nameof(materials));

        _occupancy = occupancy.ToArray();
        _materials = materials.ToArray();

        bool anyOccupied = false;
        for (int wordIndex = 0; wordIndex < _occupancy.Length; wordIndex++)
        {
            ulong bits = _occupancy[wordIndex];
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                int index = (wordIndex << 6) + bit;
                if (_materials[index] == 0)
                    throw new ArgumentException("Every occupied repeated-pattern cell must have a nonzero material ID.", nameof(materials));
                anyOccupied = true;
                bits &= bits - 1;
            }
        }

        if (!anyOccupied)
            throw new ArgumentException("An empty pattern must be represented as an empty region.", nameof(occupancy));
    }

    public MicroVoxelRegionDescriptor CreateDescriptor(MicroVoxelRegionBounds bounds, int originX, int originY, int originZ) =>
        MicroVoxelRegionDescriptor.Repeated(
            bounds, originX, originY, originZ, _occupancy, _materials);
}

internal sealed class VolumeGenerationOptions
{
    public const int MaximumPagesPerBatch = 64;
    public const int MaximumOutstandingBatches = 64;

    public int PagesPerBatch { get; }
    public long MaxInFlightBytes { get; }
    public long MaximumBatchPayloadBytes { get; }
    public int OutstandingBatchSlots { get; }

    public VolumeGenerationOptions(
        int pagesPerBatch = 4,
        long maxInFlightBytes = 512L * 1024L)
    {
        if (pagesPerBatch < 1 || pagesPerBatch > MaximumPagesPerBatch)
            throw new ArgumentOutOfRangeException(nameof(pagesPerBatch));
        if (maxInFlightBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxInFlightBytes));

        PagesPerBatch = pagesPerBatch;
        MaximumBatchPayloadBytes = checked((long)pagesPerBatch * VolumeGenerationPreflight.PayloadBytesPerPage);
        if (maxInFlightBytes < MaximumBatchPayloadBytes)
            throw new ArgumentOutOfRangeException(
                nameof(maxInFlightBytes),
                $"The in-flight budget must fit at least one batch ({MaximumBatchPayloadBytes:N0} bytes).");

        MaxInFlightBytes = maxInFlightBytes;
        OutstandingBatchSlots = (int)Math.Clamp(
            maxInFlightBytes / MaximumBatchPayloadBytes,
            1,
            MaximumOutstandingBatches);
    }
}

internal sealed class VolumeGenerationPage
{
    private readonly ulong[] _occupancy;
    private readonly ushort[] _materials;

    public int PageX { get; }
    public int PageY { get; }
    public int PageZ { get; }
    public int OccupiedCount { get; }
    public ReadOnlyMemory<ulong> Occupancy => _occupancy;
    public ReadOnlyMemory<ushort> Materials => _materials;
    public long PayloadBytes => checked(
        (long)_occupancy.Length * sizeof(ulong) +
        (long)_materials.Length * sizeof(ushort));

    internal VolumeGenerationPage(
        int pageX,
        int pageY,
        int pageZ,
        ulong[] occupancy,
        ushort[] materials,
        int occupiedCount)
    {
        if (occupancy.Length != MicroVoxelRegionStore.OccupancyWordCount ||
            materials.Length != MicroVoxelRegionStore.PageCellCount ||
            occupiedCount < 0 || occupiedCount > MicroVoxelRegionStore.PageCellCount)
            throw new ArgumentException("Generated page payload has invalid dimensions or occupancy count.");

        PageX = pageX;
        PageY = pageY;
        PageZ = pageZ;
        _occupancy = occupancy;
        _materials = materials;
        OccupiedCount = occupiedCount;
    }
}

internal sealed class VolumeGenerationBatch
{
    private readonly IReadOnlyList<MicroVoxelRegionDescriptor> _regions;
    private readonly IReadOnlyList<VolumeGenerationPage> _pages;

    public long GenerationId { get; }
    public long BatchIndex { get; }
    public long TotalPageCount { get; }
    public int ProcessedPageCount { get; }
    public long PayloadBytes { get; }
    public IReadOnlyList<MicroVoxelRegionDescriptor> Regions => _regions;
    public IReadOnlyList<VolumeGenerationPage> Pages => _pages;

    internal VolumeGenerationBatch(
        long generationId,
        long batchIndex,
        long totalPageCount,
        int processedPageCount,
        IEnumerable<MicroVoxelRegionDescriptor>? regions,
        IEnumerable<VolumeGenerationPage>? pages,
        long payloadBytes)
    {
        GenerationId = generationId;
        BatchIndex = batchIndex;
        TotalPageCount = totalPageCount;
        ProcessedPageCount = processedPageCount;
        _regions = Array.AsReadOnly((regions ?? []).ToArray());
        _pages = Array.AsReadOnly((pages ?? []).ToArray());
        PayloadBytes = payloadBytes;
    }

    public bool IsCurrent(VolumeGenerationLease lease) =>
        lease is not null && lease.GenerationId == GenerationId && lease.IsCurrent;
}

internal readonly record struct VolumeGenerationMetricsSnapshot(
    long ProcessedPages,
    long NonEmptyPages,
    long EmittedBatches,
    long PayloadBytes,
    long CurrentInFlightBytes,
    long PeakInFlightBytes,
    long CancelledWorkers,
    long FailedWorkers,
    long WorkerBatches,
    double WorkerMilliseconds,
    long WorkerAllocatedBytes,
    long WorkerInputCells,
    int PeakWorkerConcurrency);

/// <summary>
/// Thread-safe generation counters. In-flight bytes reserve the maximum page-batch
/// payload before allocation, so the peak is a hard upper bound rather than a sample
/// of only the pages that happened to contain occupied cells.
/// </summary>
internal sealed class VolumeGenerationMetrics
{
    private long _processedPages;
    private long _nonEmptyPages;
    private long _emittedBatches;
    private long _payloadBytes;
    private long _currentInFlightBytes;
    private long _peakInFlightBytes;
    private long _cancelledWorkers;
    private long _failedWorkers;
    private long _workerBatches;
    private long _workerElapsedTicks;
    private long _workerAllocatedBytes;
    private long _workerInputCells;
    private int _peakWorkerConcurrency;

    public VolumeGenerationMetricsSnapshot Snapshot => new(
        Interlocked.Read(ref _processedPages),
        Interlocked.Read(ref _nonEmptyPages),
        Interlocked.Read(ref _emittedBatches),
        Interlocked.Read(ref _payloadBytes),
        Interlocked.Read(ref _currentInFlightBytes),
        Interlocked.Read(ref _peakInFlightBytes),
        Interlocked.Read(ref _cancelledWorkers),
        Interlocked.Read(ref _failedWorkers),
        Interlocked.Read(ref _workerBatches),
        Interlocked.Read(ref _workerElapsedTicks) * 1000.0 / Stopwatch.Frequency,
        Interlocked.Read(ref _workerAllocatedBytes),
        Interlocked.Read(ref _workerInputCells),
        Volatile.Read(ref _peakWorkerConcurrency));

    internal void Reserve(long bytes)
    {
        long current = Interlocked.Add(ref _currentInFlightBytes, bytes);
        UpdateMaximum(ref _peakInFlightBytes, current);
    }

    internal void Release(long bytes) => Interlocked.Add(ref _currentInFlightBytes, -bytes);

    internal void RecordBatch(int processedPages, int nonEmptyPages, long payloadBytes)
    {
        Interlocked.Add(ref _processedPages, processedPages);
        Interlocked.Add(ref _nonEmptyPages, nonEmptyPages);
        Interlocked.Increment(ref _emittedBatches);
        Interlocked.Add(ref _payloadBytes, payloadBytes);
    }

    internal void RecordWorkerBatch(
        int concurrencyLevel,
        double milliseconds,
        long allocatedBytes,
        int inputCells)
    {
        Interlocked.Increment(ref _workerBatches);
        Interlocked.Add(ref _workerElapsedTicks, ToStopwatchTicks(milliseconds));
        Interlocked.Add(ref _workerAllocatedBytes, Math.Max(0, allocatedBytes));
        Interlocked.Add(ref _workerInputCells, Math.Max(0, inputCells));
        UpdateMaximum(ref _peakWorkerConcurrency, Math.Clamp(concurrencyLevel, 0, 4));
    }

    internal void RecordCancelled() => Interlocked.Increment(ref _cancelledWorkers);
    internal void RecordFailed() => Interlocked.Increment(ref _failedWorkers);

    private static long ToStopwatchTicks(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds <= 0) return 0;
        return (long)Math.Min(long.MaxValue, milliseconds * Stopwatch.Frequency / 1000.0);
    }

    private static void UpdateMaximum(ref int location, int value)
    {
        int current = Volatile.Read(ref location);
        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref location, value, current);
            if (observed == current) return;
            current = observed;
        }
    }

    private static void UpdateMaximum(ref long location, long value)
    {
        long current = Interlocked.Read(ref location);
        while (value > current)
        {
            long observed = Interlocked.CompareExchange(ref location, value, current);
            if (observed == current) return;
            current = observed;
        }
    }
}

/// <summary>
/// Streams bounded immutable output batches. Solid and repeated-pattern requests stay
/// as compressed descriptors; hollow-shell and procedural-mask requests produce page
/// payloads in a bounded Channel. Workers share the existing CPU scheduler and never
/// modify world state or call the renderer.
/// </summary>
internal sealed class VolumeGenerationCoordinator
{
    public async IAsyncEnumerable<VolumeGenerationBatch> GenerateAsync(
        VolumeGenerationRequest request,
        VolumeGenerationLease lease,
        CpuWorkerScheduler workerScheduler,
        VolumeGenerationOptions? options = null,
        VolumeGenerationPatternTemplate? repeatedPattern = null,
        VolumeGenerationMetrics? metrics = null,
        Func<bool>? canAdmitBatch = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(workerScheduler);

        options ??= new VolumeGenerationOptions();
        metrics ??= new VolumeGenerationMetrics();
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, lease.CancellationToken);
        CancellationToken token = linkedCancellation.Token;

        EnsureCurrent(lease, token);
        VolumeGenerationEstimate estimate = VolumeGenerationPreflight.Estimate(request);
        MicroVoxelRegionBounds bounds = GetRequestBounds(request);

        if (request.Pattern == VolumeGenerationPattern.Solid)
        {
            var descriptor = MicroVoxelRegionDescriptor.Uniform(bounds, request.MaterialId);
            var batch = new VolumeGenerationBatch(
                lease.GenerationId, 0, 0, 0, [descriptor], null, payloadBytes: 128);
            EnsureCurrent(lease, token);
            metrics.RecordBatch(0, 0, batch.PayloadBytes);
            yield return batch;
            yield break;
        }

        if (request.Pattern == VolumeGenerationPattern.RepeatedCustomShape)
        {
            if (repeatedPattern is null)
                throw new ArgumentNullException(nameof(repeatedPattern),
                    "Repeated-custom-shape generation requires an immutable 16³ pattern template.");

            var descriptor = repeatedPattern.CreateDescriptor(bounds, request.OriginX, request.OriginY, request.OriginZ);
            var batch = new VolumeGenerationBatch(
                lease.GenerationId, 0, 0, 0, [descriptor], null,
                payloadBytes: (long)MicroVoxelRegionDescriptor.PatternWordCount * sizeof(ulong) +
                    (long)MicroVoxelRegionDescriptor.PatternCellCount * sizeof(ushort));
            EnsureCurrent(lease, token);
            metrics.RecordBatch(0, 0, batch.PayloadBytes);
            yield return batch;
            yield break;
        }

        // Fully empty/full procedural masks collapse to absence/a uniform descriptor.
        // Do not walk every page or allocate empty page arrays for these common cases.
        if (request.Pattern == VolumeGenerationPattern.ProceduralMask &&
            request.OccupancyEstimateBasisPoints == 0)
            yield break;

        if (request.Pattern == VolumeGenerationPattern.ProceduralMask &&
            request.OccupancyEstimateBasisPoints == VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints)
        {
            var descriptor = MicroVoxelRegionDescriptor.Uniform(bounds, request.MaterialId);
            var batch = new VolumeGenerationBatch(
                lease.GenerationId, 0, 0, 0, [descriptor], null, payloadBytes: 128);
            EnsureCurrent(lease, token);
            metrics.RecordBatch(0, 0, batch.PayloadBytes);
            yield return batch;
            yield break;
        }

        if (request.Pattern is not (VolumeGenerationPattern.HollowShell or VolumeGenerationPattern.ProceduralMask))
            throw new ArgumentOutOfRangeException(nameof(request.Pattern));

        if (estimate.BoundingPageCount == 0)
            yield break;

        long pagesX = CountPagesAcrossAxis(request.OriginX, request.Width);
        long pagesY = CountPagesAcrossAxis(request.OriginY, request.Height);
        long pagesPerLayer = checked(pagesX * pagesY);
        long totalPages = estimate.BoundingPageCount;
        long reservedBatchBytes = options.MaximumBatchPayloadBytes;

        var batchSlots = new SemaphoreSlim(options.OutstandingBatchSlots, options.OutstandingBatchSlots);
        var channel = Channel.CreateBounded<VolumeGenerationBatch>(
            new BoundedChannelOptions(options.OutstandingBatchSlots)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        long nextPageIndex = -1;
        long nextBatchIndex = -1;
        int workerCount = Math.Clamp(workerScheduler.MaximumLimit, 1, 4);
        Task[] workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(ProduceAsync, CancellationToken.None))
            .ToArray();
        Task completion = CompleteWriterAsync(Task.WhenAll(workers), channel.Writer);

        bool consumerOwnsReservation = false;
        try
        {
            await foreach (VolumeGenerationBatch batch in channel.Reader.ReadAllAsync(token))
            {
                consumerOwnsReservation = true;
                EnsureCurrent(lease, token);
                yield return batch;

                // The consumer holds the reservation until it requests the next batch,
                // giving it time to commit/process the current immutable payload.
                batchSlots.Release();
                metrics.Release(reservedBatchBytes);
                consumerOwnsReservation = false;
            }

            await completion.ConfigureAwait(false);
        }
        finally
        {
            if (consumerOwnsReservation)
            {
                batchSlots.Release();
                metrics.Release(reservedBatchBytes);
            }
            linkedCancellation.Cancel();
            try { await Task.WhenAll(workers).ConfigureAwait(false); }
            catch { /* Preserve the producer/reader failure already delivered to the consumer. */ }

            // A worker may have successfully queued a batch just before cancellation.
            // Those batches still own byte reservations even though the consumer will
            // never receive them, so drain only after all producers have stopped.
            while (channel.Reader.TryRead(out _))
            {
                batchSlots.Release();
                metrics.Release(reservedBatchBytes);
            }

            try { await completion.ConfigureAwait(false); }
            catch { /* Preserve the producer/reader failure already delivered to the consumer. */ }
        }

        async Task ProduceAsync()
        {
            try
            {
                while (true)
                {
                    await WaitForAdmissionAsync(canAdmitBatch, token).ConfigureAwait(false);
                    await batchSlots.WaitAsync(token).ConfigureAwait(false);
                    metrics.Reserve(reservedBatchBytes);
                    bool reservationOwned = true;
                    int concurrencyLevel = 0;

                    try
                    {
                        concurrencyLevel = await AcquireWorkerSlotAsync(workerScheduler, token).ConfigureAwait(false);
                        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                        var timer = Stopwatch.StartNew();
                        var generatedPages = new List<VolumeGenerationPage>(options.PagesPerBatch);
                        int processedPages = 0;

                        for (int pageInBatch = 0; pageInBatch < options.PagesPerBatch; pageInBatch++)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!lease.IsCurrent)
                                throw new OperationCanceledException("A newer generation superseded this request.", token);

                            long pageIndex = Interlocked.Increment(ref nextPageIndex);
                            if (pageIndex >= totalPages)
                                break;

                            VolumeGenerationPage? page = GeneratePage(
                                request, pageIndex, pagesX, pagesY, pagesPerLayer);
                            processedPages++;
                            if (page is not null)
                                generatedPages.Add(page);
                        }

                        timer.Stop();
                        long allocatedBytes = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
                        int nonEmptyPages = generatedPages.Count;
                        long payloadBytes = generatedPages.Sum(page => page.PayloadBytes);
                        if (processedPages > 0)
                        {
                            metrics.RecordBatch(processedPages, nonEmptyPages, payloadBytes);
                            metrics.RecordWorkerBatch(
                                concurrencyLevel,
                                timer.Elapsed.TotalMilliseconds,
                                allocatedBytes,
                                checked(processedPages * MicroVoxelRegionStore.PageCellCount));
                        }

                        workerScheduler.WorkerFinished();
                        concurrencyLevel = 0;

                        if (processedPages == 0)
                            return;

                        var batch = new VolumeGenerationBatch(
                            lease.GenerationId,
                            Interlocked.Increment(ref nextBatchIndex),
                            totalPages,
                            processedPages,
                            null,
                            generatedPages,
                            payloadBytes);

                        EnsureCurrent(lease, token);
                        await channel.Writer.WriteAsync(batch, token).ConfigureAwait(false);
                        reservationOwned = false;
                    }
                    finally
                    {
                        if (concurrencyLevel > 0)
                            workerScheduler.WorkerFinished();
                        if (reservationOwned)
                        {
                            batchSlots.Release();
                            metrics.Release(reservedBatchBytes);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || !lease.IsCurrent)
            {
                workerScheduler.RecordCancelled();
                metrics.RecordCancelled();
                throw;
            }
            catch
            {
                workerScheduler.RecordFailed();
                metrics.RecordFailed();
                throw;
            }
        }
    }

    private static async Task WaitForAdmissionAsync(
        Func<bool>? canAdmitBatch,
        CancellationToken cancellationToken)
    {
        while (canAdmitBatch is not null && !canAdmitBatch())
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> AcquireWorkerSlotAsync(
        CpuWorkerScheduler scheduler,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scheduler.TryWorkerStarted(out int active))
                return active;

            await Task.Delay(8, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CompleteWriterAsync(
        Task producers,
        ChannelWriter<VolumeGenerationBatch> writer)
    {
        try
        {
            await producers.ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception error)
        {
            writer.TryComplete(error);
        }
    }

    private static VolumeGenerationPage? GeneratePage(
        VolumeGenerationRequest request,
        long pageIndex,
        long pagesX,
        long pagesY,
        long pagesPerLayer)
    {
        long pageOffsetX = pageIndex % pagesX;
        long pageOffsetY = (pageIndex / pagesX) % pagesY;
        long pageOffsetZ = pageIndex / pagesPerLayer;
        int pageX = checked((int)(FloorDivide(request.OriginX, MicroVoxelRegionStore.PageEdge) + pageOffsetX));
        int pageY = checked((int)(FloorDivide(request.OriginY, MicroVoxelRegionStore.PageEdge) + pageOffsetY));
        int pageZ = checked((int)(FloorDivide(request.OriginZ, MicroVoxelRegionStore.PageEdge) + pageOffsetZ));

        long pageMinX = (long)pageX * MicroVoxelRegionStore.PageEdge;
        long pageMinY = (long)pageY * MicroVoxelRegionStore.PageEdge;
        long pageMinZ = (long)pageZ * MicroVoxelRegionStore.PageEdge;
        long requestMaxX = (long)request.OriginX + request.Width - 1L;
        long requestMaxY = (long)request.OriginY + request.Height - 1L;
        long requestMaxZ = (long)request.OriginZ + request.Depth - 1L;

        int minX = (int)Math.Max(request.OriginX, pageMinX);
        int minY = (int)Math.Max(request.OriginY, pageMinY);
        int minZ = (int)Math.Max(request.OriginZ, pageMinZ);
        int maxX = (int)Math.Min(requestMaxX, pageMinX + MicroVoxelRegionStore.PageEdge - 1L);
        int maxY = (int)Math.Min(requestMaxY, pageMinY + MicroVoxelRegionStore.PageEdge - 1L);
        int maxZ = (int)Math.Min(requestMaxZ, pageMinZ + MicroVoxelRegionStore.PageEdge - 1L);

        ulong[]? occupancy = null;
        ushort[]? materials = null;
        int occupiedCount = 0;

        for (int y = minY; y <= maxY; y++)
        for (int z = minZ; z <= maxZ; z++)
        for (int x = minX; x <= maxX; x++)
        {
            bool occupied = request.Pattern switch
            {
                VolumeGenerationPattern.HollowShell =>
                    x == request.OriginX || x == requestMaxX ||
                    y == request.OriginY || y == requestMaxY ||
                    z == request.OriginZ || z == requestMaxZ,
                VolumeGenerationPattern.ProceduralMask =>
                    IsProcedurallyOccupied(x, y, z, request.Seed, request.OccupancyEstimateBasisPoints),
                _ => false
            };
            if (!occupied) continue;

            int localX = (int)(x - pageMinX);
            int localY = (int)(y - pageMinY);
            int localZ = (int)(z - pageMinZ);
            occupancy ??= new ulong[MicroVoxelRegionStore.OccupancyWordCount];
            materials ??= new ushort[MicroVoxelRegionStore.PageCellCount];
            int localIndex = (localY * MicroVoxelRegionStore.PageEdge + localZ) *
                MicroVoxelRegionStore.PageEdge + localX;
            occupancy[localIndex >> 6] |= 1UL << (localIndex & 63);
            materials[localIndex] = request.MaterialId;
            occupiedCount++;
        }

        return occupiedCount == 0
            ? null
            : new VolumeGenerationPage(pageX, pageY, pageZ, occupancy!, materials!, occupiedCount);
    }

    private static bool IsProcedurallyOccupied(int x, int y, int z, int seed, int occupancyBasisPoints)
    {
        if (occupancyBasisPoints <= 0) return false;
        if (occupancyBasisPoints >= VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints) return true;

        unchecked
        {
            ulong value = (uint)seed;
            value ^= (ulong)(uint)x * 0x9E3779B185EBCA87UL;
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
            value ^= (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
            value ^= (ulong)(uint)z * 0x165667B19E3779F9UL;
            value ^= value >> 31;
            return value % VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints < (uint)occupancyBasisPoints;
        }
    }

    private static MicroVoxelRegionBounds GetRequestBounds(VolumeGenerationRequest request) =>
        new(
            request.OriginX,
            request.OriginY,
            request.OriginZ,
            checked((int)((long)request.OriginX + request.Width - 1L)),
            checked((int)((long)request.OriginY + request.Height - 1L)),
            checked((int)((long)request.OriginZ + request.Depth - 1L)));

    private static long CountPagesAcrossAxis(int origin, long length)
    {
        long lastCoordinate = checked((long)origin + length - 1L);
        return FloorDivide(lastCoordinate, MicroVoxelRegionStore.PageEdge) -
               FloorDivide(origin, MicroVoxelRegionStore.PageEdge) + 1L;
    }

    private static long FloorDivide(long value, int divisor)
    {
        long quotient = value / divisor;
        long remainder = value % divisor;
        return remainder < 0 ? quotient - 1L : quotient;
    }

    private static void EnsureCurrent(VolumeGenerationLease lease, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!lease.IsCurrent)
            throw new OperationCanceledException("A newer generation superseded this request.", token);
    }
}
