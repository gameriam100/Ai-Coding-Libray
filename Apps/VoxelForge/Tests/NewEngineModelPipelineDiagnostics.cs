using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Native;

internal static class NewEngineModelPipelineDiagnostics
{
    public static void RunAll()
    {
        BudgetGateRejectsFarTileQueue();
        var world = new VoxelWorldStore();
        RenderDistanceBudgetController governor = CreateGovernor();
        WorldRegionCoordinate region = new(0, 0, 0);
        world.SetVoxel(0, 0, 0, 1);

        using var builder = new BlockingFirstBuildModelBuilder();
        var coordinator = new RegionModelBuildCoordinator(world, builder, workerCount: 1, queueCapacity: 1);
        try
        {
            Check(coordinator.TryQueueFar(region, governor), "Model build was not queued.");
            Check(builder.Started.Wait(TimeSpan.FromSeconds(5)), "Model worker did not begin its build.");

            world.SetVoxel(1, 0, 0, 2);
            governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
            Check(coordinator.TryQueueFar(region, governor), "Updated model revision could not be queued behind an active build.");
            builder.Release.Set();

            bool completed = SpinWait.SpinUntil(
                () => coordinator.StaleJobs == 1 && coordinator.CompletedJobs == 1,
                TimeSpan.FromSeconds(5));
            Check(completed, "Model pipeline did not reject stale output and publish the current revision.");
            Check(coordinator.FailedJobs == 0, "Valid model build was reported as failed.");
            Check(coordinator.ActiveJobs == 0 && coordinator.QueuedJobs == 0, "Model worker did not drain its bounded queue.");

            Check(coordinator.TryDequeueReady(out RegionModelBuildResult? result) && result is not null,
                "Completed model geometry was not made available to the host.");
            Check(result!.Region == region, "Model result belongs to the wrong tile.");
            Check(result.SourceRevision == world.CaptureRegionSnapshot(region).Revision,
                "Model result was not built from the latest region revision.");
            Check(result.Geometry.TriangleCount == 1, "Model geometry payload was corrupted.");

            world.ApplyEdits(
            [
                new VoxelEdit(0, 0, 0, 0),
                new VoxelEdit(1, 0, 0, 0)
            ]);
            Check(!world.CaptureRegionSnapshot(region).HasData, "Test world did not become empty.");
            governor.Update(CreateTelemetry(), 32, 4, TimeSpan.FromSeconds(2));
            Check(coordinator.TryQueueFar(region, governor), "Empty model tile was not queued for removal.");
            Check(SpinWait.SpinUntil(() => coordinator.CompletedJobs == 2, TimeSpan.FromSeconds(5)),
                "Empty model tile removal result was not published.");

            bool foundEmpty = false;
            while (coordinator.TryDequeueReady(out RegionModelBuildResult? next))
                foundEmpty |= next!.Region == region && next.Geometry.IsEmpty;
            Check(foundEmpty, "Deleting the last source voxels did not produce an empty model tile result.");
        }
        finally
        {
            builder.Release.Set();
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
        1024L * 1024 * 1024, 128L * 1024 * 1024, 0,
        8192L * 1024 * 1024, 1024L * 1024 * 1024,
        32L * 1024 * 1024, 16L * 1024 * 1024,
        8L * 1024 * 1024, 8L * 1024 * 1024,
        8L * 1024 * 1024, 0, 12, 16.67);

    private static void BudgetGateRejectsFarTileQueue()
    {
        var world = new VoxelWorldStore();
        world.SetVoxel(0, 0, 0, 1);
        world.SetVoxel(32, 0, 0, 2);
        world.SetVoxel(64, 0, 0, 3);
        var governor = new RenderDistanceBudgetController();
        var coordinator = new RegionModelBuildCoordinator(world);
        WorldRegionCoordinate region = new(0, 0, 0);
        try
        {
            var constrained = new RenderResourceTelemetry(
                gpuBudgetBytes: 1024L * 1024 * 1024,
                gpuResidentBytes: 980L * 1024 * 1024,
                gpuPendingUploadBytes: 0,
                ramBudgetBytes: 8192L * 1024 * 1024,
                ramResidentBytes: 1024L * 1024 * 1024,
                estimatedFarTileGpuBytes: 64L * 1024 * 1024,
                estimatedFarTileRamBytes: 32L * 1024 * 1024,
                estimatedNearChunkGpuBytes: 8L * 1024 * 1024,
                estimatedNearChunkRamBytes: 8L * 1024 * 1024,
                configuredUploadLimitBytesPerFrame: 8L * 1024 * 1024,
                gpuAllocationFailuresSinceSample: 0,
                averageFrameTimeMilliseconds: 12,
                targetFrameTimeMilliseconds: 16.67);
            governor.Update(constrained, 32, 4, TimeSpan.FromSeconds(2));
            Check(!coordinator.TryQueueFar(region, governor),
                "Far model build bypassed the resource reserve.");

            var healthy = new RenderResourceTelemetry(
                1024L * 1024 * 1024,
                128L * 1024 * 1024,
                0,
                8192L * 1024 * 1024,
                1024L * 1024 * 1024,
                32L * 1024 * 1024,
                16L * 1024 * 1024,
                8L * 1024 * 1024,
                8L * 1024 * 1024,
                8L * 1024 * 1024,
                0,
                12,
                16.67);
            governor.Update(healthy, 32, 4, TimeSpan.FromSeconds(2));
            Check(coordinator.TryQueueFar(region, governor),
                "Far model build was not admitted after resource headroom recovered.");
            Check(coordinator.TryQueueFar(new WorldRegionCoordinate(1, 0, 0), governor),
                "Second available far-tile admission was not accepted.");
            Check(!coordinator.TryQueueFar(new WorldRegionCoordinate(2, 0, 0), governor),
                "Far model scheduler exceeded its two-tile burst limit.");
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private sealed class BlockingFirstBuildModelBuilder : IRegionModelBuilder, IDisposable
    {
        private int _buildCount;

        public ManualResetEventSlim Started { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);

        public RegionModelGeometry Build(WorldRegionSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _buildCount) == 1)
            {
                Started.Set();
                Release.Wait(cancellationToken);
            }

            return new RegionModelGeometry(
                [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f],
                ReadOnlySpan<float>.Empty,
                ReadOnlySpan<float>.Empty,
                [0u, 1u, 2u],
                [1]);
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
