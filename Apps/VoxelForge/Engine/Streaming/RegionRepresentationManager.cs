using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Streaming;

public enum RegionRepresentationState : byte
{
    ModelOnly = 0,
    PreparingChunks = 1,
    EditableChunks = 2,
    ReturningToModel = 3
}

public enum RepresentationWorkKind : byte
{
    PrepareChunks = 0,
    CancelPreparation = 1,
    BuildModel = 2,
    CancelModelBuild = 3
}

public readonly record struct RepresentationPolicy
{
    public const float AbsoluteMaximumEditReachBlocks = 4f;

    public RepresentationPolicy(
        float maxEditReachBlocks = 4f,
        float chunkPrepareDistanceBlocks = 20f,
        float returnToModelDistanceBlocks = 36f)
    {
        if (!float.IsFinite(maxEditReachBlocks) ||
            maxEditReachBlocks <= 0 ||
            maxEditReachBlocks > AbsoluteMaximumEditReachBlocks)
            throw new ArgumentOutOfRangeException(nameof(maxEditReachBlocks),
                $"Edit reach must be greater than zero and no more than {AbsoluteMaximumEditReachBlocks:0} blocks.");
        if (!float.IsFinite(chunkPrepareDistanceBlocks) || chunkPrepareDistanceBlocks <= maxEditReachBlocks)
            throw new ArgumentOutOfRangeException(nameof(chunkPrepareDistanceBlocks));
        if (!float.IsFinite(returnToModelDistanceBlocks) || returnToModelDistanceBlocks <= chunkPrepareDistanceBlocks)
            throw new ArgumentOutOfRangeException(nameof(returnToModelDistanceBlocks));

        MaxEditReachBlocks = maxEditReachBlocks;
        ChunkPrepareDistanceBlocks = chunkPrepareDistanceBlocks;
        ReturnToModelDistanceBlocks = returnToModelDistanceBlocks;
    }

    public float MaxEditReachBlocks { get; }
    public float ChunkPrepareDistanceBlocks { get; }
    public float ReturnToModelDistanceBlocks { get; }

    public static RepresentationPolicy Default => new(4f, 20f, 36f);
}

public readonly record struct RepresentationWorkRequest(
    WorldRegionCoordinate Region,
    RepresentationWorkKind Kind,
    long Token,
    long SourceRevision);

public readonly record struct EditAccessResult(bool Allowed, string Reason)
{
    public static EditAccessResult Permit => new(true, string.Empty);
}

public sealed class RegionRepresentationManager
{
    private sealed class Entry
    {
        public RegionRepresentationState State = RegionRepresentationState.ModelOnly;
        public long Token;
        public long SourceRevision;
    }

    private readonly object _sync = new();
    private readonly Dictionary<WorldRegionCoordinate, Entry> _entries = new();

    public RegionRepresentationManager(RepresentationPolicy? policy = null)
    {
        Policy = policy ?? RepresentationPolicy.Default;
        if (!float.IsFinite(Policy.MaxEditReachBlocks) || Policy.MaxEditReachBlocks <= 0 ||
            !float.IsFinite(Policy.ChunkPrepareDistanceBlocks) ||
            Policy.ChunkPrepareDistanceBlocks <= Policy.MaxEditReachBlocks ||
            !float.IsFinite(Policy.ReturnToModelDistanceBlocks) ||
            Policy.ReturnToModelDistanceBlocks <= Policy.ChunkPrepareDistanceBlocks)
            throw new ArgumentException("Representation policy requires a finite edit range and a positive hysteresis band.", nameof(policy));
    }

    public RepresentationPolicy Policy { get; }

    public RegionRepresentationState GetState(WorldRegionCoordinate region)
    {
        lock (_sync)
            return _entries.TryGetValue(region, out Entry? entry)
                ? entry.State
                : RegionRepresentationState.ModelOnly;
    }

    public bool IsModelVisible(WorldRegionCoordinate region)
    {
        RegionRepresentationState state = GetState(region);
        return state is RegionRepresentationState.ModelOnly or RegionRepresentationState.PreparingChunks;
    }

    public bool AreChunksVisible(WorldRegionCoordinate region)
    {
        RegionRepresentationState state = GetState(region);
        return state is RegionRepresentationState.EditableChunks or RegionRepresentationState.ReturningToModel;
    }

    public bool TryExecuteEdits<T>(
        IEnumerable<(WorldRegionCoordinate Region, float TargetDistanceBlocks)> targets,
        Func<T> commit,
        out T result,
        out string refusalReason)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(commit);

        var targetList = targets.Distinct().ToArray();
        lock (_sync)
        {
            foreach ((WorldRegionCoordinate region, float distance) in targetList)
            {
                if (!float.IsFinite(distance) || distance < 0 || distance > Policy.MaxEditReachBlocks)
                {
                    result = default!;
                    refusalReason = $"Target is outside the {Policy.MaxEditReachBlocks:0.##}-block edit reach.";
                    return false;
                }

                if (!_entries.TryGetValue(region, out Entry? entry) ||
                    entry.State != RegionRepresentationState.EditableChunks)
                {
                    result = default!;
                    refusalReason = "Target region is not in editable chunk mode.";
                    return false;
                }
            }

            result = commit();
            refusalReason = string.Empty;
            return true;
        }
    }

    public EditAccessResult CanEdit(WorldRegionCoordinate region, float targetDistanceBlocks)
    {
        if (!float.IsFinite(targetDistanceBlocks) || targetDistanceBlocks < 0 ||
            targetDistanceBlocks > Policy.MaxEditReachBlocks)
            return new EditAccessResult(false, $"Target is outside the {Policy.MaxEditReachBlocks:0.##}-block edit reach.");

        if (GetState(region) != RegionRepresentationState.EditableChunks)
            return new EditAccessResult(false, "Region is not in editable chunk mode.");

        return EditAccessResult.Permit;
    }

    public RepresentationWorkRequest? UpdateDistance(
        WorldRegionCoordinate region,
        float distanceToRegionBlocks,
        long currentSourceRevision)
    {
        if (!float.IsFinite(distanceToRegionBlocks) || distanceToRegionBlocks < 0)
            throw new ArgumentOutOfRangeException(nameof(distanceToRegionBlocks));
        if (currentSourceRevision < 0)
            throw new ArgumentOutOfRangeException(nameof(currentSourceRevision));

        lock (_sync)
        {
            if (!_entries.TryGetValue(region, out Entry? entry))
            {
                entry = new Entry();
                _entries.Add(region, entry);
            }

            switch (entry.State)
            {
                case RegionRepresentationState.ModelOnly:
                    if (distanceToRegionBlocks > Policy.ChunkPrepareDistanceBlocks)
                        return null;
                    return BeginWork(entry, region, RegionRepresentationState.PreparingChunks,
                        RepresentationWorkKind.PrepareChunks, currentSourceRevision);

                case RegionRepresentationState.PreparingChunks:
                    if (distanceToRegionBlocks > Policy.ReturnToModelDistanceBlocks)
                    {
                        RepresentationWorkRequest cancel = CreateRequest(entry, region,
                            RepresentationWorkKind.CancelPreparation, currentSourceRevision);
                        entry.State = RegionRepresentationState.ModelOnly;
                        entry.SourceRevision = currentSourceRevision;
                        return cancel;
                    }

                    if (entry.SourceRevision != currentSourceRevision)
                        return BeginWork(entry, region, RegionRepresentationState.PreparingChunks,
                            RepresentationWorkKind.PrepareChunks, currentSourceRevision);
                    return null;

                case RegionRepresentationState.EditableChunks:
                    if (distanceToRegionBlocks <= Policy.ReturnToModelDistanceBlocks)
                        return null;
                    return BeginWork(entry, region, RegionRepresentationState.ReturningToModel,
                        RepresentationWorkKind.BuildModel, currentSourceRevision);

                case RegionRepresentationState.ReturningToModel:
                    if (distanceToRegionBlocks <= Policy.ChunkPrepareDistanceBlocks)
                    {
                        RepresentationWorkRequest cancel = CreateRequest(entry, region,
                            RepresentationWorkKind.CancelModelBuild, currentSourceRevision);
                        entry.State = RegionRepresentationState.EditableChunks;
                        entry.SourceRevision = currentSourceRevision;
                        return cancel;
                    }

                    if (entry.SourceRevision != currentSourceRevision)
                        return BeginWork(entry, region, RegionRepresentationState.ReturningToModel,
                            RepresentationWorkKind.BuildModel, currentSourceRevision);
                    return null;

                default:
                    throw new InvalidOperationException("Unknown region representation state.");
            }
        }
    }

    public bool CompleteChunkPreparation(
        RepresentationWorkRequest request,
        bool meshesReady,
        bool collisionReady,
        VoxelWorldStore world)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (request.Kind != RepresentationWorkKind.PrepareChunks || !meshesReady || !collisionReady)
            return false;

        lock (_sync)
        {
            if (!TryGetCurrentEntry(request, RegionRepresentationState.PreparingChunks, out Entry entry))
                return false;
            if (!world.IsCurrentRegionRevision(request.Region, request.SourceRevision))
                return false;

            entry.State = RegionRepresentationState.EditableChunks;
            return true;
        }
    }

    public bool CompleteModelBuild(
        RepresentationWorkRequest request,
        bool modelReady,
        WorldRegionSnapshot snapshot,
        VoxelWorldStore world)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(world);
        if (request.Kind != RepresentationWorkKind.BuildModel ||
            !modelReady ||
            snapshot.Coordinate != request.Region ||
            snapshot.Revision != request.SourceRevision)
            return false;

        lock (_sync)
        {
            if (!TryGetCurrentEntry(request, RegionRepresentationState.ReturningToModel, out Entry entry))
                return false;
            if (!world.IsCurrent(snapshot))
                return false;

            entry.State = RegionRepresentationState.ModelOnly;
            return true;
        }
    }

    public bool FailWork(RepresentationWorkRequest request)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(request.Region, out Entry? entry) ||
                entry.Token != request.Token ||
                entry.SourceRevision != request.SourceRevision)
                return false;

            if (request.Kind == RepresentationWorkKind.PrepareChunks &&
                entry.State == RegionRepresentationState.PreparingChunks)
                entry.State = RegionRepresentationState.ModelOnly;
            else if (request.Kind == RepresentationWorkKind.BuildModel &&
                entry.State == RegionRepresentationState.ReturningToModel)
                entry.State = RegionRepresentationState.EditableChunks;
            else
                return false;

            entry.Token = checked(entry.Token + 1);
            return true;
        }
    }

    private static RepresentationWorkRequest BeginWork(
        Entry entry,
        WorldRegionCoordinate region,
        RegionRepresentationState nextState,
        RepresentationWorkKind kind,
        long sourceRevision)
    {
        entry.Token = checked(entry.Token + 1);
        entry.SourceRevision = sourceRevision;
        entry.State = nextState;
        return new RepresentationWorkRequest(region, kind, entry.Token, sourceRevision);
    }

    private static RepresentationWorkRequest CreateRequest(
        Entry entry,
        WorldRegionCoordinate region,
        RepresentationWorkKind kind,
        long sourceRevision)
    {
        entry.Token = checked(entry.Token + 1);
        entry.SourceRevision = sourceRevision;
        return new RepresentationWorkRequest(region, kind, entry.Token, sourceRevision);
    }

    private bool TryGetCurrentEntry(
        RepresentationWorkRequest request,
        RegionRepresentationState expectedState,
        out Entry entry)
    {
        if (_entries.TryGetValue(request.Region, out Entry? current) &&
            current.State == expectedState &&
            current.Token == request.Token &&
            current.SourceRevision == request.SourceRevision)
        {
            entry = current;
            return true;
        }

        entry = null!;
        return false;
    }
}
