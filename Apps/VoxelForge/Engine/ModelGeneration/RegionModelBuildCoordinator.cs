using System.Collections.Concurrent;
using System.Threading.Channels;
using VoxelForge.Engine.World;
using VoxelForge.Engine.Streaming;

namespace VoxelForge.Engine.ModelGeneration;

public sealed class RegionModelGeometry
{
    private readonly float[] _positions;
    private readonly float[] _normals;
    private readonly float[] _textureCoordinates;
    private readonly uint[] _indices;
    private readonly ushort[] _triangleMaterials;

    public RegionModelGeometry(
        ReadOnlySpan<float> positions,
        ReadOnlySpan<float> normals,
        ReadOnlySpan<float> textureCoordinates,
        ReadOnlySpan<uint> indices,
        ReadOnlySpan<ushort> triangleMaterials)
    {
        if (positions.IsEmpty && normals.IsEmpty && textureCoordinates.IsEmpty && indices.IsEmpty && triangleMaterials.IsEmpty)
        {
            _positions = Array.Empty<float>();
            _normals = Array.Empty<float>();
            _textureCoordinates = Array.Empty<float>();
            _indices = Array.Empty<uint>();
            _triangleMaterials = Array.Empty<ushort>();
            return;
        }

        if (positions.Length == 0 || positions.Length % 3 != 0)
            throw new ArgumentException("Model positions must contain complete XYZ vertices.", nameof(positions));
        int vertexCount = positions.Length / 3;
        if (!normals.IsEmpty && normals.Length != positions.Length)
            throw new ArgumentException("Model normals must match the position count.", nameof(normals));
        if (!textureCoordinates.IsEmpty && textureCoordinates.Length != vertexCount * 2)
            throw new ArgumentException("Model UVs must contain one pair per vertex.", nameof(textureCoordinates));
        if (indices.IsEmpty || indices.Length % 3 != 0)
            throw new ArgumentException("Model indices must contain complete triangles.", nameof(indices));
        if (triangleMaterials.Length != indices.Length / 3)
            throw new ArgumentException("Each model triangle must have one material ID.", nameof(triangleMaterials));
        foreach (uint index in indices)
            if (index >= vertexCount)
                throw new ArgumentOutOfRangeException(nameof(indices), "Model index references a missing vertex.");
        if (triangleMaterials.Contains((ushort)0))
            throw new ArgumentException("Triangle material ID zero is reserved for empty space.", nameof(triangleMaterials));
        foreach (float value in positions)
            if (!float.IsFinite(value))
                throw new ArgumentException("Model positions must be finite.", nameof(positions));
        foreach (float value in normals)
            if (!float.IsFinite(value))
                throw new ArgumentException("Model normals must be finite.", nameof(normals));
        foreach (float value in textureCoordinates)
            if (!float.IsFinite(value))
                throw new ArgumentException("Model UVs must be finite.", nameof(textureCoordinates));

        _positions = positions.ToArray();
        _normals = normals.ToArray();
        _textureCoordinates = textureCoordinates.ToArray();
        _indices = indices.ToArray();
        _triangleMaterials = triangleMaterials.ToArray();
    }

    public static RegionModelGeometry Empty { get; } = new(
        ReadOnlySpan<float>.Empty,
        ReadOnlySpan<float>.Empty,
        ReadOnlySpan<float>.Empty,
        ReadOnlySpan<uint>.Empty,
        ReadOnlySpan<ushort>.Empty);

    public bool IsEmpty => _indices.Length == 0;
    public int VertexCount => _positions.Length / 3;
    public int TriangleCount => _indices.Length / 3;
    public long EstimatedBytes =>
        (long)_positions.Length * sizeof(float) +
        (long)_normals.Length * sizeof(float) +
        (long)_textureCoordinates.Length * sizeof(float) +
        (long)_indices.Length * sizeof(uint) +
        (long)_triangleMaterials.Length * sizeof(ushort);

    public ReadOnlyMemory<float> Positions => _positions;
    public ReadOnlyMemory<float> Normals => _normals;
    public ReadOnlyMemory<float> TextureCoordinates => _textureCoordinates;
    public ReadOnlyMemory<uint> Indices => _indices;
    public ReadOnlyMemory<ushort> TriangleMaterials => _triangleMaterials;
}

public interface IRegionModelBuilder
{
    RegionModelGeometry Build(WorldRegionSnapshot snapshot, CancellationToken cancellationToken);
}

public sealed class RegionModelBuildResult
{
    internal RegionModelBuildResult(WorldRegionSnapshot source, RegionModelGeometry geometry)
    {
        Source = source;
        Geometry = geometry;
    }

    public WorldRegionCoordinate Region => Source.Coordinate;
    public long SourceRevision => Source.Revision;
    public WorldRegionSnapshot Source { get; }
    public RegionModelGeometry Geometry { get; }
}

public readonly record struct RegionModelBuildFailure(
    WorldRegionCoordinate Region,
    long SourceRevision,
    string Message);

public sealed class RegionModelBuildCoordinator : IAsyncDisposable
{
    private readonly VoxelWorldStore _world;
    private readonly IRegionModelBuilder _builder;
    private readonly Channel<WorldRegionSnapshot> _queue;
    private readonly ConcurrentQueue<RegionModelBuildResult> _ready = new();
    private readonly ConcurrentQueue<RegionModelBuildFailure> _failures = new();
    private readonly SemaphoreSlim _readySlots;
    private int _failureCount;
    private readonly Dictionary<WorldRegionCoordinate, long> _pending = new();
    private readonly Dictionary<WorldRegionCoordinate, long> _readyRevisions = new();
    private readonly object _pendingSync = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;
    private int _queuedJobs;
    private int _activeJobs;
    private long _completedJobs;
    private long _staleJobs;
    private long _failedJobs;

    public RegionModelBuildCoordinator(
        VoxelWorldStore world,
        IRegionModelBuilder? builder = null,
        int workerCount = 1,
        int queueCapacity = 4)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _builder = builder ?? new VoxelRegionModelBuilder();
        if (workerCount is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(workerCount));
        if (queueCapacity is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));

        QueueCapacity = queueCapacity;
        WorkerCount = workerCount;
        _readySlots = new SemaphoreSlim(queueCapacity, queueCapacity);
        _queue = Channel.CreateBounded<WorldRegionSnapshot>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = workerCount == 1,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(() => WorkerLoopAsync(_shutdown.Token)))
            .ToArray();
    }

    public int WorkerCount { get; }
    public int QueueCapacity { get; }
    public int QueuedJobs => Volatile.Read(ref _queuedJobs);
    public int ActiveJobs => Volatile.Read(ref _activeJobs);
    public long CompletedJobs => Interlocked.Read(ref _completedJobs);
    public long StaleJobs => Interlocked.Read(ref _staleJobs);
    public long FailedJobs => Interlocked.Read(ref _failedJobs);

    public bool TryQueueFar(WorldRegionCoordinate region, RenderDistanceBudgetController governor)
    {
        ArgumentNullException.ThrowIfNull(governor);
        return TryQueueCore(region, governor);
    }

    private bool TryQueueCore(
        WorldRegionCoordinate region,
        RenderDistanceBudgetController? governor)
    {
        WorldRegionSnapshot snapshot = _world.CaptureRegionSnapshot(region);
        if (!snapshot.HasData && snapshot.Revision == 0)
            return false;

        lock (_pendingSync)
        {
            if ((_pending.TryGetValue(region, out long pendingRevision) &&
                 pendingRevision >= snapshot.Revision) ||
                (_readyRevisions.TryGetValue(region, out long readyRevision) &&
                 readyRevision >= snapshot.Revision))
                return false;

            bool consumedAdmission = governor is not null;
            if (consumedAdmission && !governor!.TryConsumeFarModelTileAdmission())
                return false;

            if (!_queue.Writer.TryWrite(snapshot))
            {
                if (consumedAdmission)
                    governor!.ReturnFarModelTileAdmission();
                return false;
            }

            _pending[region] = snapshot.Revision;
            Interlocked.Increment(ref _queuedJobs);
            return true;
        }
    }

    public bool TryDequeueReady(out RegionModelBuildResult? result)
    {
        if (!_ready.TryDequeue(out result))
            return false;

        lock (_pendingSync)
        {
            if (_readyRevisions.TryGetValue(result.Region, out long revision) &&
                revision == result.SourceRevision)
                _readyRevisions.Remove(result.Region);
        }

        _readySlots.Release();
        return true;
    }

    public bool TryDequeueFailure(out RegionModelBuildFailure failure)
    {
        if (!_failures.TryDequeue(out failure))
            return false;
        Interlocked.Decrement(ref _failureCount);
        return true;
    }

    private async Task WorkerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (WorldRegionSnapshot snapshot in _queue.Reader.ReadAllAsync(cancellationToken))
            {
                Interlocked.Decrement(ref _queuedJobs);
                Interlocked.Increment(ref _activeJobs);
                try
                {
                    RegionModelGeometry geometry = snapshot.HasData
                        ? _builder.Build(snapshot, cancellationToken)
                        : RegionModelGeometry.Empty;
                    cancellationToken.ThrowIfCancellationRequested();

                    bool current = _world.IsCurrent(snapshot);
                    bool ownsPendingSlot;
                    lock (_pendingSync)
                    {
                        ownsPendingSlot = _pending.TryGetValue(snapshot.Coordinate, out long pendingRevision) &&
                            pendingRevision == snapshot.Revision;
                    }

                    if (!current || !ownsPendingSlot)
                    {
                        Interlocked.Increment(ref _staleJobs);
                        continue;
                    }

                    await _readySlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                    current = _world.IsCurrent(snapshot);
                    bool published = false;
                    lock (_pendingSync)
                    {
                        ownsPendingSlot = _pending.TryGetValue(snapshot.Coordinate, out long pendingRevision) &&
                            pendingRevision == snapshot.Revision;
                        if (ownsPendingSlot)
                        {
                            _pending.Remove(snapshot.Coordinate);
                            if (current)
                            {
                                _readyRevisions[snapshot.Coordinate] = snapshot.Revision;
                                _ready.Enqueue(new RegionModelBuildResult(snapshot, geometry));
                                published = true;
                            }
                        }
                    }

                    if (published)
                        Interlocked.Increment(ref _completedJobs);
                    else
                    {
                        _readySlots.Release();
                        Interlocked.Increment(ref _staleJobs);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    lock (_pendingSync)
                    {
                        if (_pending.TryGetValue(snapshot.Coordinate, out long pendingRevision) &&
                            pendingRevision == snapshot.Revision)
                            _pending.Remove(snapshot.Coordinate);
                    }
                    _failures.Enqueue(new RegionModelBuildFailure(
                        snapshot.Coordinate, snapshot.Revision, exception.Message));
                    int failureCount = Interlocked.Increment(ref _failureCount);
                    if (failureCount > 64 && _failures.TryDequeue(out _))
                        Interlocked.Decrement(ref _failureCount);
                    Interlocked.Increment(ref _failedJobs);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeJobs);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _readySlots.Dispose();
        _shutdown.Dispose();
    }
}
