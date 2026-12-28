using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.World;

namespace VoxelForge.Native;

internal static class NewEngineModelPipelineDiagnostics
{
    public static void RunAll()
    {
        var world = new VoxelWorldStore();
        WorldRegionCoordinate region = new(0, 0, 0);
        world.SetVoxel(0, 0, 0, 1);

        using var builder = new BlockingFirstBuildModelBuilder();
        var coordinator = new RegionModelBuildCoordinator(world, builder, workerCount: 1, queueCapacity: 1);
        try
        {
            Check(coordinator.TryQueue(region), "Model build was not queued.");
            Check(builder.Started.Wait(TimeSpan.FromSeconds(5)), "Model worker did not begin its build.");

            world.SetVoxel(1, 0, 0, 2);
            Check(coordinator.TryQueue(region), "Updated model revision could not be queued behind an active build.");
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
            Check(coordinator.TryQueue(region), "Empty model tile was not queued for removal.");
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
