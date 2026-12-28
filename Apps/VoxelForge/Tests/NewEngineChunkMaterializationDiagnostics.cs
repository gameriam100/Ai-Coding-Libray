using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;
using EngineMicroVoxelBounds = VoxelForge.Engine.World.MicroVoxelBounds;
using EngineMicroVoxelEncoding = VoxelForge.Engine.World.MicroVoxelEncoding;
using EngineMicroVoxelRegionDescriptor = VoxelForge.Engine.World.MicroVoxelRegionDescriptor;

namespace VoxelForge.Native;

internal static class NewEngineChunkMaterializationDiagnostics
{
    public static void RunAll()
    {
        MaterializesCanonicalPayloads();
        RegionMaterializationIsBounded();
        ResidentCacheIsBoundedAndRevisionAware();
        RegionPreparationHandsOffOnlyCurrentChunks();
        StaleResultsAreRejected();
    }

    private static void MaterializesCanonicalPayloads()
    {
        var world = new VoxelWorldStore();
        var occupancy = new byte[CustomShapeDescriptor.OccupancyByteCount];
        occupancy[0] = 1;
        world.RegisterShapeDescriptor(new CustomShapeDescriptor(701, occupancy));
        world.ApplyCellEdits(
        [
            new VoxelCellEdit(0, 0, 0, VoxelCell.Solid(4)),
            new VoxelCellEdit(1, 0, 0, VoxelCell.Custom(5, 701))
        ]);
        world.SetMicroVoxelRegion(new EngineMicroVoxelRegionDescriptor(
            702,
            new ChunkCoordinate(0, 0, 0),
            new EngineMicroVoxelBounds(0, 0, 0, 15, 15, 15),
            EngineMicroVoxelEncoding.Uniform,
            uniformMaterialId: 6));

        var coordinator = new ChunkMaterializationCoordinator(world, workerCount: 1, queueCapacity: 2, readyCapacity: 2);
        RenderDistanceBudgetController governor = CreateGovernor();
        try
        {
        Check(coordinator.TryQueueNearbyChunk(new ChunkCoordinate(0, 0, 0), governor), "Editable chunk was not queued.");
        Check(SpinWait.SpinUntil(() => coordinator.CompletedJobs == 1, TimeSpan.FromSeconds(5)),
            "Editable chunk was not materialized.");

        Check(coordinator.TryDequeueReady(out MaterializedVoxelChunk? chunk) && chunk is not null,
            "Materialized chunk result was not published.");
        Check(chunk!.OccupiedBlockCount == 2 && chunk.IsBlockOccupied(0, 0, 0) && chunk.IsBlockOccupied(1, 0, 0),
            "Materialized block occupancy is incorrect.");
        Check(chunk.CustomShapeCount == 1 && chunk.MicroVoxelRegionCount == 1,
            "Materialized chunk lost custom shape or microvoxel descriptors.");
        Check(chunk.Source.GetVoxel(1, 0, 0) == 5 && chunk.Source.GetMicroVoxel(2, 2, 2) == 6,
            "Materialized snapshot lost source material payload.");
        Check(coordinator.IsCurrent(chunk), "Fresh materialized chunk was marked stale.");
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void RegionMaterializationIsBounded()
    {
        var world = new VoxelWorldStore();
        var coordinator = new ChunkMaterializationCoordinator(
            world, workerCount: 1, queueCapacity: WorldRegionCoordinate.ChunkCount,
            readyCapacity: WorldRegionCoordinate.ChunkCount);
        RenderDistanceBudgetController governor = CreateGovernor();
        try
        {
        WorldRegionCoordinate region = new(-1, 0, 1);
        int queued = coordinator.TryQueueNearbyRegion(region, governor);
        governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
        queued += coordinator.TryQueueNearbyRegion(region, governor);
        Check(queued == WorldRegionCoordinate.ChunkCount, "One 2x2x2 model tile did not schedule exactly eight editable chunks.");
        Check(coordinator.QueuedJobs + coordinator.ActiveJobs <= WorldRegionCoordinate.ChunkCount,
            "Region materialization scheduled unbounded work.");

        Check(SpinWait.SpinUntil(() => coordinator.CompletedJobs == WorldRegionCoordinate.ChunkCount,
            TimeSpan.FromSeconds(5)), "Region materialization did not complete its eight chunk snapshots.");

        int received = 0;
        while (coordinator.TryDequeueReady(out MaterializedVoxelChunk? chunk))
        {
            Check(chunk is not null && chunk.SourceRevision == 0, "Empty source chunk snapshot was not preserved.");
            received++;
        }
        Check(received == WorldRegionCoordinate.ChunkCount, "Region materialization did not publish all eight snapshots.");
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void ResidentCacheIsBoundedAndRevisionAware()
    {
        var world = new VoxelWorldStore();
        ChunkCoordinate first = new(0, 0, 0);
        ChunkCoordinate second = new(1, 0, 0);
        world.SetVoxel(0, 0, 0, 1);

        const long oneChunkCapacity =
            WorldCoordinates.VoxelsPerChunk * 16L + WorldCoordinates.VoxelsPerChunk / 64L * sizeof(ulong);
        var coordinator = new ChunkMaterializationCoordinator(
            world, workerCount: 1, queueCapacity: 2, readyCapacity: 2,
            residentCapacityBytes: oneChunkCapacity);
        RenderDistanceBudgetController governor = CreateGovernor();
        try
        {
            Check(coordinator.TryQueueNearbyChunk(first, governor), "Initial resident chunk was not queued.");
            Check(SpinWait.SpinUntil(() => coordinator.CompletedJobs == 1, TimeSpan.FromSeconds(5)),
                "Initial resident chunk was not materialized.");
            Check(coordinator.TryDequeueReady(out MaterializedVoxelChunk? initial) && initial is not null,
                "Initial resident chunk was not published.");
            Check(coordinator.TryGetResidentChunk(first, out MaterializedVoxelChunk? cached) &&
                cached!.SourceRevision == initial!.SourceRevision,
                "Dequeued chunk was not retained in the resident cache.");

            governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
            Check(!coordinator.TryQueueNearbyChunk(first, governor),
                "A current resident chunk was queued for duplicate materialization.");

            world.SetVoxel(1, 0, 0, 2);
            Check(!coordinator.TryGetResidentChunk(first, out _),
                "A resident chunk from an older source revision remained available.");
            Check(coordinator.TryQueueNearbyChunk(first, governor),
                "An edited resident chunk could not be rematerialized.");
            Check(SpinWait.SpinUntil(() => coordinator.CompletedJobs == 2, TimeSpan.FromSeconds(5)),
                "Edited resident chunk was not rematerialized.");
            Check(coordinator.TryDequeueReady(out MaterializedVoxelChunk? updated) && updated is not null &&
                updated.SourceRevision > initial.SourceRevision,
                "Updated resident revision was not published.");

            world.SetVoxel(16, 0, 0, 3);
            governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
            Check(coordinator.TryQueueNearbyChunk(second, governor),
                "Second resident chunk was not queued.");
            Check(SpinWait.SpinUntil(() => coordinator.CompletedJobs == 3, TimeSpan.FromSeconds(5)),
                "Second resident chunk was not materialized.");
            Check(coordinator.TryDequeueReady(out MaterializedVoxelChunk? newest) && newest is not null,
                "Second resident chunk was not published.");

            Check(coordinator.ResidentChunkCount == 1 && coordinator.ResidentBytes <= oneChunkCapacity,
                "Resident cache exceeded its configured byte capacity.");
            Check(!coordinator.TryGetResidentChunk(first, out _) &&
                coordinator.TryGetResidentChunk(second, out MaterializedVoxelChunk? secondResident) &&
                secondResident!.SourceRevision == newest!.SourceRevision,
                "Least-recently-used resident eviction did not retain the newest chunk.");
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void RegionPreparationHandsOffOnlyCurrentChunks()
    {
        var world = new VoxelWorldStore();
        var region = new WorldRegionCoordinate(0, 0, 0);
        var representations = new RegionRepresentationManager();
        var materializations = new ChunkMaterializationCoordinator(
            world, workerCount: 2, queueCapacity: 8, readyCapacity: 8);
        RenderDistanceBudgetController governor = CreateGovernor();
        var preparation = new RegionChunkPreparationService(
            world, representations, materializations, governor);
        try
        {
            RepresentationWorkRequest? request = preparation.UpdateDistance(region, 20);
            Check(request is { Kind: RepresentationWorkKind.PrepareChunks },
                "Entering the preparation radius did not start chunk preparation.");
            Check(representations.IsModelVisible(region) && !representations.AreChunksVisible(region),
                "The model was hidden before editable chunks were ready.");
            Check(SpinWait.SpinUntil(() => materializations.CompletedJobs >= 4, TimeSpan.FromSeconds(5)),
                "The first admitted chunk batch was not materialized.");
            Check(preparation.Pump(WorldRegionCoordinate.ChunkCount) == 4,
                "First ready chunk batch was not transferred into resident ownership.");

            governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
            preparation.Pump(WorldRegionCoordinate.ChunkCount);
            Check(SpinWait.SpinUntil(() => materializations.CompletedJobs == WorldRegionCoordinate.ChunkCount,
                TimeSpan.FromSeconds(5)), "The region's deferred chunks were not materialized.");
            Check(preparation.Pump(WorldRegionCoordinate.ChunkCount) == 4,
                "Deferred region chunks were not transferred into resident ownership.");
            Check(preparation.TryGetPreparedRegion(region, out MaterializedVoxelChunk[] chunks) &&
                chunks.Length == WorldRegionCoordinate.ChunkCount &&
                chunks.All(chunk => materializations.IsCurrent(chunk)),
                "The complete current region was not available to the next preparation stage.");
            Check(representations.IsModelVisible(region) && !representations.AreChunksVisible(region),
                "Materialization alone switched the region away from its model.");
            Check(!preparation.CompleteChunkPreparation(request!.Value, meshesReady: false, collisionReady: false),
                "Representation switched without mesh and collision readiness.");
            Check(preparation.CompleteChunkPreparation(request.Value, meshesReady: true, collisionReady: true) &&
                representations.AreChunksVisible(region) && !representations.IsModelVisible(region),
                "A fully prepared region did not transfer representation ownership.");
        }
        finally
        {
            materializations.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void StaleResultsAreRejected()
    {
        var world = new VoxelWorldStore();
        ChunkCoordinate coordinate = new(0, 0, 0);
        world.SetVoxel(0, 0, 0, 1);

        using var materializer = new BlockingFirstMaterializer();
        var coordinator = new ChunkMaterializationCoordinator(
            world, materializer, workerCount: 1, queueCapacity: 1, readyCapacity: 1);
        RenderDistanceBudgetController governor = CreateGovernor();
        try
        {
        Check(coordinator.TryQueueNearbyChunk(coordinate, governor), "Initial materialization was not queued.");
        Check(materializer.Started.Wait(TimeSpan.FromSeconds(5)), "Chunk materializer did not start.");
        world.SetVoxel(1, 0, 0, 2);
        governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
        Check(coordinator.TryQueueNearbyChunk(coordinate, governor), "Newer chunk revision could not be queued.");
        materializer.Release.Set();

        Check(SpinWait.SpinUntil(
            () => coordinator.StaleJobs == 1 && coordinator.CompletedJobs == 1,
            TimeSpan.FromSeconds(5)), "Stale materialization was not rejected before publishing the current chunk.");
        Check(coordinator.TryDequeueReady(out MaterializedVoxelChunk? result) && result is not null,
            "Current materialized chunk was not published.");
        Check(result!.Source.GetVoxel(0, 0, 0) == 1 && result.Source.GetVoxel(1, 0, 0) == 2,
            "Materialized chunk did not use the latest canonical source revision.");
        Check(coordinator.FailedJobs == 0, "Valid chunk materialization was reported as a failure.");
        }
        finally
        {
            materializer.Release.Set();
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static RenderDistanceBudgetController CreateGovernor()
    {
        var governor = new RenderDistanceBudgetController();
        governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
        return governor;
    }

    private static RenderResourceTelemetry CreateTelemetry() => new(
        gpuBudgetBytes: 1024L * 1024 * 1024,
        gpuResidentBytes: 128L * 1024 * 1024,
        gpuPendingUploadBytes: 0,
        ramBudgetBytes: 8192L * 1024 * 1024,
        ramResidentBytes: 1024L * 1024 * 1024,
        estimatedFarTileGpuBytes: 32L * 1024 * 1024,
        estimatedFarTileRamBytes: 16L * 1024 * 1024,
        estimatedNearChunkGpuBytes: 8L * 1024 * 1024,
        estimatedNearChunkRamBytes: 8L * 1024 * 1024,
        configuredUploadLimitBytesPerFrame: 8L * 1024 * 1024,
        gpuAllocationFailuresSinceSample: 0,
        averageFrameTimeMilliseconds: 12,
        targetFrameTimeMilliseconds: 16.67);

    private sealed class BlockingFirstMaterializer : IEditableChunkMaterializer, IDisposable
    {
        private int _count;
        public ManualResetEventSlim Started { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);

        public MaterializedVoxelChunk Materialize(VoxelChunkSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _count) == 1)
            {
                Started.Set();
                Release.Wait(cancellationToken);
            }

            return new DefaultEditableChunkMaterializer().Materialize(snapshot, cancellationToken);
        }

        public void Dispose()
        {
            Started.Dispose();
            Release.Dispose();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
