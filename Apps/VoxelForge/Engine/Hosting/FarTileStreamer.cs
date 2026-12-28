using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Hosting;

internal sealed class FarTileStreamer(EngineContext context, NearRegionStreamer near)
{
    private const int MaximumWaitingResults = 4;

    private readonly Dictionary<WorldRegionCoordinate, long> _shown = [];
    private readonly Dictionary<WorldRegionCoordinate, RegionModelBuildResult> _waiting = [];
    private readonly Dictionary<WorldRegionCoordinate, RepresentationWorkRequest> _returning = [];
    private readonly Dictionary<WorldRegionCoordinate, long> _failed = [];

    internal UploadCredit Credit { get; } = new();
    internal int ModelCount => _shown.Count;

    internal void Track(RepresentationWorkRequest request)
    {
        if (request.Kind == RepresentationWorkKind.BuildModel)
            _returning[request.Region] = request;
        else
            _returning.Remove(request.Region);
    }

    internal bool NeedsWork(WorldRegionCoordinate region)
    {
        long revision = context.World.GetRegionRevision(region);
        if (_failed.TryGetValue(region, out long failed) && failed == revision)
            return false;
        if (_returning.ContainsKey(region))
            return true;
        RegionRepresentationState state = context.Representations.GetState(region);
        return state is RegionRepresentationState.ModelOnly or RegionRepresentationState.PreparingChunks &&
            (!_shown.TryGetValue(region, out long shown) || shown != revision);
    }

    internal void Pump(IEnumerable<WorldRegionCoordinate> wanted)
    {
        CollectResults();
        foreach (WorldRegionCoordinate region in _returning.Keys.Concat(wanted).Distinct().ToArray())
        {
            if (!NeedsWork(region))
                continue;
            if (context.World.GetRegionRevision(region) == 0)
                Show(region, context.World.CaptureRegionSnapshot(region), RegionModelGeometry.Empty);
            else if (_waiting.TryGetValue(region, out RegionModelBuildResult? result))
                Show(region, result.Source, result.Geometry);
            else if (context.Budget.FarModelTileAdmissionsRemaining > 0)
                context.Models.TryQueueFar(region, context.Budget);
        }
    }

    internal void Release(WorldRegionCoordinate region)
    {
        _waiting.Remove(region);
        _returning.Remove(region);
        _shown.Remove(region);
        context.Sink.Release(region);
    }

    internal IEnumerable<WorldRegionCoordinate> Shown => _shown.Keys;

    private void CollectResults()
    {
        foreach ((WorldRegionCoordinate region, RegionModelBuildResult result) in _waiting.ToArray())
            if (!context.World.IsCurrent(result.Source))
                _waiting.Remove(region);

        while (_waiting.Count < MaximumWaitingResults && context.Models.TryDequeueReady(out RegionModelBuildResult? ready))
            if (ready is not null && context.World.IsCurrent(ready.Source))
                _waiting[ready.Region] = ready;

        while (context.Models.TryDequeueFailure(out RegionModelBuildFailure failure))
        {
            _failed[failure.Region] = failure.SourceRevision;
            context.LastFailure = failure.Message;
            if (_returning.Remove(failure.Region, out RepresentationWorkRequest request))
                context.Representations.FailWork(request);
        }
    }

    private void Show(WorldRegionCoordinate region, WorldRegionSnapshot source, RegionModelGeometry geometry)
    {
        long bytes = geometry.EstimatedBytes;
        if (!geometry.IsEmpty && (!Credit.Fits(bytes) || !Credit.CanSpend(bytes)))
            return;

        bool returning = _returning.TryGetValue(region, out RepresentationWorkRequest request);
        if (!context.Sink.TryShowModel(region, geometry))
            return;
        if (returning && !context.Representations.CompleteModelBuild(request, true, source, context.World))
            return;

        if (!geometry.IsEmpty)
        {
            Credit.Spend(bytes);
            context.UploadedBytes += bytes;
        }
        _returning.Remove(region);
        _waiting.Remove(region);
        _shown[region] = source.Revision;
        if (returning)
            near.Drop(region);
    }
}