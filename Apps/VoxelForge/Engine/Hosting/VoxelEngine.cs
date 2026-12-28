using System.Numerics;
using VoxelForge.Engine.Collision;
using VoxelForge.Engine.Editing;
using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Hosting;

public sealed class VoxelEngine : IAsyncDisposable
{
    private readonly EngineContext _context;
    private readonly NearRegionStreamer _near;
    private readonly FarTileStreamer _far;
    private readonly EngineEditor _editor;
    private readonly ViewRegions _view;
    private int _radiusChunks;
    private bool _disposed;
    private bool _stopped;

    public VoxelEngine(VoxelWorldStore world, IEngineRenderSink sink, EngineSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(sink);
        EngineSettings resolved = settings ?? new EngineSettings();
        resolved.Validate();
        _context = new EngineContext(world, sink, resolved);
        _near = new NearRegionStreamer(_context);
        _far = new FarTileStreamer(_context, _near);
        _editor = new EngineEditor(_context);
        _view = new ViewRegions(_context);
    }

    public bool IsRunning { get; private set; }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stopped)
            throw new InvalidOperationException("A stopped engine cannot restart; create a new one.");
        IsRunning = true;
    }

    public void Stop()
    {
        IsRunning = false;
        _stopped = true;
        foreach (WorldRegionCoordinate region in _far.Shown.Concat(_near.Regions).Distinct().ToArray())
        {
            _near.Drop(region);
            _far.Release(region);
        }
    }

    public void Resize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _context.Sink.Resize(width, height);
    }

    public void SetViewer(Vector3 position)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            throw new ArgumentOutOfRangeException(nameof(position));
        _context.Viewer = position;
    }

    public void Tick(RenderResourceTelemetry telemetry, TimeSpan elapsed)
    {
        if (!IsRunning)
            return;

        _view.Refresh();
        int requested = _context.Settings.HorizontalRadiusChunks;
        bool pending = _view.Wanted.Any(_far.NeedsWork);
        int current = pending ? Math.Min(_radiusChunks, requested - 1) : requested;
        RenderDistanceBudgetDecision decision = _context.Budget.Update(telemetry, requested, current, elapsed);
        if (decision.AllowFarModelGeneration)
            _radiusChunks = Math.Max(_radiusChunks, decision.MaximumRadiusChunks);

        long limit = telemetry.ConfiguredUploadLimitBytesPerFrame;
        _near.Credit.Refill(_context.Budget.NearGpuUploadBytesRemaining, limit);
        _far.Credit.Refill(_context.Budget.FarGpuUploadBytesRemaining, limit);

        UpdateRepresentations();
        _near.Pump();
        _far.Pump(_view.Wanted.Where(region => _view.IsWithin(region, _radiusChunks)));
        foreach (WorldRegionCoordinate region in _far.Shown.Where(_view.IsExpired).ToArray())
        {
            _near.Drop(region);
            _far.Release(region);
        }
    }

    public WorldEditResult TryEdit(IReadOnlyList<VoxelCellEdit> edits) => IsRunning
        ? _editor.Apply(edits)
        : new WorldEditResult(false, null, "Engine is stopped.");

    public WorldEditResult Undo() => IsRunning ? _editor.Undo() : new WorldEditResult(false, null, "Engine is stopped.");

    public WorldEditResult Redo() => IsRunning ? _editor.Redo() : new WorldEditResult(false, null, "Engine is stopped.");

    public bool IsBlocked(int x, int y, int z)
    {
        VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(x, y, z);
        return !_near.TryGetCollider(address.Chunk, out ChunkCollider? collider) || collider!.IsSolid(address.Index);
    }

    public RegionRepresentationState GetState(WorldRegionCoordinate region) => _context.Representations.GetState(region);

    public EngineDiagnostics GetDiagnostics() => new(
        _view.Wanted.GroupBy(_context.Representations.GetState).ToDictionary(group => group.Key, group => group.Count()),
        _far.ModelCount,
        _near.ChunkMeshCount,
        _context.Chunks.ResidentChunkCount,
        _context.Chunks.ResidentBytes,
        _context.Models.QueuedJobs,
        _context.Chunks.QueuedJobs,
        _near.ActiveJobs,
        _context.Models.StaleJobs + _context.Chunks.StaleJobs,
        _context.Models.FailedJobs + _context.Chunks.FailedJobs,
        _context.UploadedBytes,
        new Dictionary<string, long>(_editor.Refusals),
        _context.LastFailure);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        Stop();
        _disposed = true;
        _near.Stop();
        await _context.DisposeAsync().ConfigureAwait(false);
    }

    private void UpdateRepresentations()
    {
        foreach (WorldRegionCoordinate region in _view.Wanted)
        {
            float distance = _context.DistanceToRegion(region);
            RegionRepresentationState state = _context.Representations.GetState(region);
            if (state == RegionRepresentationState.ModelOnly &&
                (distance > _context.Settings.Policy.ChunkPrepareDistanceBlocks || _near.IsBlocked(region)))
                continue;
            if (_context.Preparation.UpdateDistance(region, distance) is { } request)
            {
                _near.Track(request);
                _far.Track(request);
            }
        }
    }
}