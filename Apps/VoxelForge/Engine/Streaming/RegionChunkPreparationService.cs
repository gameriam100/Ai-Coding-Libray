using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Streaming;

/// <summary>
/// Bridges representation state changes to bounded nearby-chunk materialization.
/// The distant model remains visible until a later mesh/collision stage completes.
/// </summary>
public sealed class RegionChunkPreparationService
{
    private readonly object _sync = new();
    private readonly Dictionary<WorldRegionCoordinate, RepresentationWorkRequest> _active = new();
    private readonly VoxelWorldStore _world;
    private readonly RegionRepresentationManager _representations;
    private readonly ChunkMaterializationCoordinator _materializations;
    private readonly RenderDistanceBudgetController _budget;

    public RegionChunkPreparationService(
        VoxelWorldStore world,
        RegionRepresentationManager representations,
        ChunkMaterializationCoordinator materializations,
        RenderDistanceBudgetController budget)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _representations = representations ?? throw new ArgumentNullException(nameof(representations));
        _materializations = materializations ?? throw new ArgumentNullException(nameof(materializations));
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
    }

    public RepresentationWorkRequest? UpdateDistance(
        WorldRegionCoordinate region,
        float distanceToRegionBlocks)
    {
        long sourceRevision = _world.GetRegionRevision(region);
        RepresentationWorkRequest? request =
            _representations.UpdateDistance(region, distanceToRegionBlocks, sourceRevision);
        if (request is not { } work)
            return null;

        lock (_sync)
        {
            if (work.Kind == RepresentationWorkKind.PrepareChunks)
                _active[region] = work;
            else
                _active.Remove(region);
        }

        if (work.Kind == RepresentationWorkKind.PrepareChunks)
            _materializations.TryQueueNearbyRegion(region, _budget);

        return work;
    }

    /// <summary>Publishes ready chunks into the resident cache and retries deferred region admissions.</summary>
    public int Pump(int maxReadyResults = 16)
    {
        if (maxReadyResults is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(maxReadyResults));

        int published = 0;
        while (published < maxReadyResults && _materializations.TryDequeueReady(out _))
            published++;

        while (_materializations.TryDequeueFailure(out ChunkMaterializationFailure failure))
        {
            RepresentationWorkRequest? failedRequest = null;
            lock (_sync)
            {
                foreach (RepresentationWorkRequest request in _active.Values)
                {
                    if (request.SourceRevision != failure.SourceRevision ||
                        !ContainsChunk(request.Region, failure.Chunk))
                        continue;
                    failedRequest = request;
                    break;
                }
            }

            if (failedRequest is { } failed)
                FailPreparation(failed);
        }

        RepresentationWorkRequest[] requests;
        lock (_sync)
            requests = _active.Values.ToArray();

        foreach (RepresentationWorkRequest request in requests)
        {
            if (_representations.GetState(request.Region) != RegionRepresentationState.PreparingChunks ||
                !_world.IsCurrentRegionRevision(request.Region, request.SourceRevision))
            {
                RemoveActive(request);
                continue;
            }

            _materializations.TryQueueNearbyRegion(request.Region, _budget);
        }

        return published;
    }

    /// <summary>Returns all eight current immutable chunks for Step 14 mesh/collision preparation.</summary>
    public bool TryGetPreparedRegion(
        WorldRegionCoordinate region,
        out MaterializedVoxelChunk[] chunks)
    {
        chunks = Array.Empty<MaterializedVoxelChunk>();
        if (!TryGetActive(region, out RepresentationWorkRequest request) ||
            _representations.GetState(region) != RegionRepresentationState.PreparingChunks ||
            !_world.IsCurrentRegionRevision(region, request.SourceRevision))
            return false;

        var prepared = new MaterializedVoxelChunk[WorldRegionCoordinate.ChunkCount];
        int index = 0;
        foreach (ChunkCoordinate coordinate in region.EnumerateChunks())
        {
            if (!_materializations.TryGetResidentChunk(coordinate, out MaterializedVoxelChunk? chunk) ||
                chunk is null || !_materializations.IsCurrent(chunk))
                return false;
            prepared[index++] = chunk;
        }

        chunks = prepared;
        return true;
    }

    /// <summary>Representation can switch only after all chunks and both Step 14 products are ready.</summary>
    public bool CompleteChunkPreparation(
        RepresentationWorkRequest request,
        bool meshesReady,
        bool collisionReady)
    {
        if (!IsActive(request) || !meshesReady || !collisionReady ||
            !TryGetPreparedRegion(request.Region, out _))
            return false;

        if (!_representations.CompleteChunkPreparation(request, meshesReady, collisionReady, _world))
            return false;

        RemoveActive(request);
        return true;
    }

    public bool FailPreparation(RepresentationWorkRequest request)
    {
        if (!IsActive(request) || !_representations.FailWork(request))
            return false;
        RemoveActive(request);
        return true;
    }

    private bool TryGetActive(WorldRegionCoordinate region, out RepresentationWorkRequest request)
    {
        lock (_sync)
            return _active.TryGetValue(region, out request);
    }

    private bool IsActive(RepresentationWorkRequest request)
    {
        lock (_sync)
            return _active.TryGetValue(request.Region, out RepresentationWorkRequest current) &&
                current == request;
    }

    private void RemoveActive(RepresentationWorkRequest request)
    {
        lock (_sync)
        {
            if (_active.TryGetValue(request.Region, out RepresentationWorkRequest current) &&
                current == request)
                _active.Remove(request.Region);
        }
    }

    private static bool ContainsChunk(WorldRegionCoordinate region, ChunkCoordinate chunk)
    {
        foreach (ChunkCoordinate candidate in region.EnumerateChunks())
            if (candidate == chunk)
                return true;
        return false;
    }
}
