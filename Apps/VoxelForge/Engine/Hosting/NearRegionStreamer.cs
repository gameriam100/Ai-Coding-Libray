using VoxelForge.Engine.Collision;
using VoxelForge.Engine.Meshing;
using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Hosting;

internal sealed record BuiltChunk(ChunkMeshingSnapshot Source, RegionModelGeometry Geometry, ChunkCollider Collider);

internal sealed class NearRegionStreamer(EngineContext context)
{
    private sealed class Job(RepresentationWorkRequest? request, Task<BuiltChunk[]> task)
    {
        public RepresentationWorkRequest? Request { get; } = request;
        public Task<BuiltChunk[]> Task { get; } = task;
        public int Staged { get; set; }
    }

    private readonly Dictionary<WorldRegionCoordinate, RepresentationWorkRequest> _preparing = [];
    private readonly Dictionary<WorldRegionCoordinate, Job> _jobs = [];
    private readonly Dictionary<ChunkCoordinate, BuiltChunk> _live = [];
    private readonly Dictionary<WorldRegionCoordinate, long> _blocked = [];
    private readonly CancellationTokenSource _shutdown = new();

    internal UploadCredit Credit { get; } = new();
    internal int ChunkMeshCount => _live.Count;
    internal int ActiveJobs => _jobs.Values.Count(job => !job.Task.IsCompleted);

    internal IEnumerable<WorldRegionCoordinate> Regions =>
        _live.Keys.Select(WorldRegionCoordinate.FromChunk).Concat(_jobs.Keys).Distinct();

    internal bool IsBlocked(WorldRegionCoordinate region) =>
        _blocked.TryGetValue(region, out long revision) && context.World.IsCurrentRegionRevision(region, revision);

    internal void Track(RepresentationWorkRequest request)
    {
        if (request.Kind == RepresentationWorkKind.PrepareChunks)
            _preparing[request.Region] = request;
        else
            Cancel(request.Region);
    }

    internal bool TryGetCollider(ChunkCoordinate chunk, out ChunkCollider? collider)
    {
        collider = _live.TryGetValue(chunk, out BuiltChunk? built) ? built.Collider : null;
        return collider is not null;
    }

    internal void Pump()
    {
        context.Preparation.Pump();
        foreach (RepresentationWorkRequest request in _preparing.Values.ToArray())
        {
            if (_jobs.Count >= context.Settings.MaximumMeshJobs)
                break;
            if (!_jobs.ContainsKey(request.Region) && context.Preparation.TryGetPreparedRegion(request.Region, out _))
                Start(request.Region, request, request.Region.EnumerateChunks().ToArray());
        }

        foreach (WorldRegionCoordinate region in _live.Keys.Select(WorldRegionCoordinate.FromChunk).Distinct().ToArray())
        {
            if (_jobs.Count >= context.Settings.MaximumMeshJobs)
                break;
            if (_jobs.ContainsKey(region) || IsBlocked(region) ||
                context.Representations.GetState(region) != RegionRepresentationState.EditableChunks)
                continue;
            ChunkCoordinate[] stale = region.EnumerateChunks()
                .Where(chunk => _live.TryGetValue(chunk, out BuiltChunk? built) && !context.World.IsCurrent(built.Source))
                .ToArray();
            if (stale.Length != 0)
                Start(region, null, stale);
        }

        foreach ((WorldRegionCoordinate region, Job job) in _jobs.ToArray())
            if (job.Task.IsCompleted)
                Publish(region, job);
    }

    internal void Cancel(WorldRegionCoordinate region)
    {
        _preparing.Remove(region);
        if (_jobs.Remove(region))
            context.Sink.DiscardStagedChunks(region);
    }

    internal void Drop(WorldRegionCoordinate region)
    {
        Cancel(region);
        foreach (ChunkCoordinate chunk in region.EnumerateChunks())
            _live.Remove(chunk);
    }

    internal void Stop() => _shutdown.Cancel();

    private void Start(WorldRegionCoordinate region, RepresentationWorkRequest? request, ChunkCoordinate[] chunks)
    {
        CancellationToken token = _shutdown.Token;
        VoxelWorldStore world = context.World;
        _jobs[region] = new Job(request, Task.Run(() => chunks.Select(chunk =>
        {
            ChunkMeshingSnapshot source = world.CaptureChunkNeighborhood(chunk);
            return new BuiltChunk(source, ChunkMesher.Build(source, token), new ChunkCollider(source.Center));
        }).ToArray(), token));
    }

    private void Publish(WorldRegionCoordinate region, Job job)
    {
        if (!job.Task.IsCompletedSuccessfully)
        {
            Block(region, job, job.Task.Exception?.GetBaseException().Message ?? "Meshing was cancelled.");
            return;
        }

        BuiltChunk[] built = job.Task.Result;
        bool superseded = job.Request is { } pending &&
            (!_preparing.TryGetValue(region, out RepresentationWorkRequest latest) || latest != pending);
        if (superseded || built.Any(chunk => !context.World.IsCurrent(chunk.Source)))
        {
            _jobs.Remove(region);
            context.Sink.DiscardStagedChunks(region);
            return;
        }

        while (job.Staged < built.Length)
        {
            BuiltChunk next = built[job.Staged];
            long bytes = next.Geometry.EstimatedBytes;
            if (!Credit.Fits(bytes))
            {
                if (bytes > 0)
                    context.LastFailure = $"Chunk upload of {bytes} bytes exceeds the per-frame limit.";
                return;
            }
            if (!Credit.CanSpend(bytes) || !context.Sink.TryStageChunk(next.Source.Center.Coordinate, next.Geometry))
                return;
            Credit.Spend(bytes);
            context.UploadedBytes += bytes;
            job.Staged++;
        }

        if (job.Request is { } request && !context.Preparation.CompleteChunkPreparation(request, true, true))
            return;

        context.Sink.CommitChunks(region);
        foreach (BuiltChunk chunk in built)
            _live[chunk.Source.Center.Coordinate] = chunk;
        _preparing.Remove(region);
        _jobs.Remove(region);
    }

    private void Block(WorldRegionCoordinate region, Job job, string reason)
    {
        _blocked[region] = context.World.GetRegionRevision(region);
        context.LastFailure = reason;
        if (job.Request is { } request)
            context.Preparation.FailPreparation(request);
        Cancel(region);
    }
}