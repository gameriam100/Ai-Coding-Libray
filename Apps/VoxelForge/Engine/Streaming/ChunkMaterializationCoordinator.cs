using System.Collections.Concurrent;
using System.Threading.Channels;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Streaming;

public sealed class MaterializedVoxelChunk
{
    private readonly ulong[] _occupancy;

    internal MaterializedVoxelChunk(VoxelChunkSnapshot source)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        _occupancy = new ulong[WorldCoordinates.VoxelsPerChunk / 64];

        int occupied = 0;
        ReadOnlySpan<VoxelCell> cells = source.Cells.Span;
        for (int index = 0; index < cells.Length; index++)
        {
            if (!cells[index].IsOccupied)
                continue;
            _occupancy[index >> 6] |= 1UL << (index & 63);
            occupied++;
        }

        OccupiedBlockCount = occupied;
    }

    public VoxelChunkSnapshot Source { get; }
    public ChunkCoordinate Coordinate => Source.Coordinate;
    public long SourceRevision => Source.Revision;
    public int OccupiedBlockCount { get; }
    public int CustomShapeCount => Source.CustomShapes.Count;
    public int MicroVoxelRegionCount => Source.MicroVoxelRegions.Count;
    public bool HasData => Source.HasData;
    public ReadOnlyMemory<ulong> Occupancy => _occupancy;
    public long EstimatedBytes => (long)_occupancy.Length * sizeof(ulong) + Source.EstimatedBytes;

    public bool IsBlockOccupied(int localX, int localY, int localZ)
    {
        VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(localX, localY, localZ);
        if (address.Chunk != default)
            throw new ArgumentOutOfRangeException(nameof(localX), "Coordinates must be local to this chunk.");
        int index = address.Index;
        return (_occupancy[index >> 6] & (1UL << (index & 63))) != 0;
    }
}

public interface IEditableChunkMaterializer
{
    MaterializedVoxelChunk Materialize(VoxelChunkSnapshot snapshot, CancellationToken cancellationToken);
}

public sealed class DefaultEditableChunkMaterializer : IEditableChunkMaterializer
{
    public MaterializedVoxelChunk Materialize(VoxelChunkSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        return new MaterializedVoxelChunk(snapshot);
    }
}

public readonly record struct ChunkMaterializationFailure(
    ChunkCoordinate Chunk,
    long SourceRevision,
    string Message);

public sealed class ChunkMaterializationCoordinator : IAsyncDisposable
{
    private readonly record struct Request(ChunkCoordinate Chunk, long SourceRevision);

    private readonly VoxelWorldStore _world;
    private readonly IEditableChunkMaterializer _materializer;
    private readonly Channel<Request> _queue;
    private readonly ConcurrentQueue<MaterializedVoxelChunk> _ready = new();
    private readonly ConcurrentQueue<ChunkMaterializationFailure> _failures = new();
    private sealed record ResidentEntry(MaterializedVoxelChunk Chunk, LinkedListNode<ChunkCoordinate> Node);

    private readonly Dictionary<ChunkCoordinate, long> _pending = new();
    private readonly Dictionary<ChunkCoordinate, long> _readyRevisions = new();
    private readonly Dictionary<ChunkCoordinate, ResidentEntry> _residentChunks = new();
    private readonly LinkedList<ChunkCoordinate> _residentLru = new();
    private readonly object _pendingSync = new();
    private readonly long _residentCapacityBytes;
    private long _residentBytes;
    private readonly SemaphoreSlim _readySlots;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;
    private int _queuedJobs;
    private int _activeJobs;
    private int _failureCount;
    private long _completedJobs;
    private long _staleJobs;
    private long _failedJobs;

    public ChunkMaterializationCoordinator(
        VoxelWorldStore world,
        IEditableChunkMaterializer? materializer = null,
        int workerCount = 1,
        int queueCapacity = 16,
        int readyCapacity = 16,
        long residentCapacityBytes = 64L * 1024 * 1024)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _materializer = materializer ?? new DefaultEditableChunkMaterializer();
        if (workerCount is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(workerCount));
        if (queueCapacity is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        if (readyCapacity is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(readyCapacity));
        if (residentCapacityBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(residentCapacityBytes));

        WorkerCount = workerCount;
        QueueCapacity = queueCapacity;
        ReadyCapacity = readyCapacity;
        ResidentCapacityBytes = _residentCapacityBytes = residentCapacityBytes;
        _queue = Channel.CreateBounded<Request>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = workerCount == 1,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _readySlots = new SemaphoreSlim(readyCapacity, readyCapacity);
        _workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(() => WorkerLoopAsync(_shutdown.Token)))
            .ToArray();
    }

    public int WorkerCount { get; }
    public int QueueCapacity { get; }
    public int ReadyCapacity { get; }
    public long ResidentCapacityBytes { get; }
    public int ResidentChunkCount { get { lock (_pendingSync) return _residentChunks.Count; } }
    public long ResidentBytes { get { lock (_pendingSync) return _residentBytes; } }
    public int QueuedJobs => Volatile.Read(ref _queuedJobs);
    public int ActiveJobs => Volatile.Read(ref _activeJobs);
    public long CompletedJobs => Interlocked.Read(ref _completedJobs);
    public long StaleJobs => Interlocked.Read(ref _staleJobs);
    public long FailedJobs => Interlocked.Read(ref _failedJobs);

    public bool TryQueueNearbyChunk(
        ChunkCoordinate coordinate,
        RenderDistanceBudgetController governor)
    {
        ArgumentNullException.ThrowIfNull(governor);
        long sourceRevision = _world.GetChunkRevision(coordinate);
        lock (_pendingSync)
        {
            if (_residentChunks.TryGetValue(coordinate, out ResidentEntry? resident))
            {
                if (resident.Chunk.SourceRevision == sourceRevision)
                {
                    TouchResident_NoLock(resident);
                    return false;
                }
                RemoveResident_NoLock(coordinate);
            }

            if ((_pending.TryGetValue(coordinate, out long pendingRevision) &&
                 pendingRevision >= sourceRevision) ||
                (_readyRevisions.TryGetValue(coordinate, out long readyRevision) &&
                 readyRevision >= sourceRevision))
                return false;

            if (!governor.TryConsumeNearChunkAdmission())
                return false;

            if (!_queue.Writer.TryWrite(new Request(coordinate, sourceRevision)))
            {
                governor.ReturnNearChunkAdmission();
                return false;
            }

            _pending[coordinate] = sourceRevision;
            Interlocked.Increment(ref _queuedJobs);
            return true;
        }
    }

    public int TryQueueNearbyRegion(
        WorldRegionCoordinate region,
        RenderDistanceBudgetController governor)
    {
        ArgumentNullException.ThrowIfNull(governor);
        int queued = 0;
        foreach (ChunkCoordinate chunk in region.EnumerateChunks())
            if (TryQueueNearbyChunk(chunk, governor))
                queued++;
        return queued;
    }

    public bool TryDequeueReady(out MaterializedVoxelChunk? chunk)
    {
        while (_ready.TryDequeue(out chunk))
        {
            bool current = _world.IsCurrent(chunk.Source);
            lock (_pendingSync)
            {
                if (_readyRevisions.TryGetValue(chunk.Coordinate, out long revision) &&
                    revision == chunk.SourceRevision)
                    _readyRevisions.Remove(chunk.Coordinate);
                if (current)
                    StoreResident_NoLock(chunk);
            }

            _readySlots.Release();
            if (current)
                return true;

            chunk = null;
            Interlocked.Increment(ref _staleJobs);
        }

        chunk = null;
        return false;
    }

    public bool TryGetResidentChunk(ChunkCoordinate coordinate, out MaterializedVoxelChunk? chunk)
    {
        long sourceRevision = _world.GetChunkRevision(coordinate);
        lock (_pendingSync)
        {
            if (!_residentChunks.TryGetValue(coordinate, out ResidentEntry? resident))
            {
                chunk = null;
                return false;
            }

            if (resident.Chunk.SourceRevision != sourceRevision)
            {
                RemoveResident_NoLock(coordinate);
                chunk = null;
                return false;
            }

            TouchResident_NoLock(resident);
            chunk = resident.Chunk;
            return true;
        }
    }

    public bool RemoveResidentChunk(ChunkCoordinate coordinate)
    {
        lock (_pendingSync)
            return RemoveResident_NoLock(coordinate);
    }

    private void StoreResident_NoLock(MaterializedVoxelChunk chunk)
    {
        long bytes = chunk.EstimatedBytes;
        if (_residentCapacityBytes == 0 || bytes <= 0 || bytes > _residentCapacityBytes)
            return;

        RemoveResident_NoLock(chunk.Coordinate);
        while (_residentBytes > _residentCapacityBytes - bytes && _residentLru.Last is { } oldest)
            RemoveResident_NoLock(oldest.Value);

        LinkedListNode<ChunkCoordinate> node = _residentLru.AddFirst(chunk.Coordinate);
        _residentChunks.Add(chunk.Coordinate, new ResidentEntry(chunk, node));
        _residentBytes += bytes;
    }

    private void TouchResident_NoLock(ResidentEntry entry)
    {
        _residentLru.Remove(entry.Node);
        _residentLru.AddFirst(entry.Node);
    }

    private bool RemoveResident_NoLock(ChunkCoordinate coordinate)
    {
        if (!_residentChunks.Remove(coordinate, out ResidentEntry? resident))
            return false;
        _residentLru.Remove(resident.Node);
        _residentBytes -= resident.Chunk.EstimatedBytes;
        return true;
    }

    public bool TryDequeueFailure(out ChunkMaterializationFailure failure)
    {
        if (!_failures.TryDequeue(out failure))
            return false;
        Interlocked.Decrement(ref _failureCount);
        return true;
    }

    public bool IsCurrent(MaterializedVoxelChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        return _world.IsCurrent(chunk.Source);
    }

    private async Task WorkerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (Request request in _queue.Reader.ReadAllAsync(cancellationToken))
            {
                Interlocked.Decrement(ref _queuedJobs);
                Interlocked.Increment(ref _activeJobs);
                try
                {
                    VoxelChunkSnapshot snapshot = _world.CaptureSnapshot(request.Chunk);
                    if (snapshot.Revision != request.SourceRevision || !_world.IsCurrent(snapshot))
                    {
                        RemovePendingIfOwned(request);
                        Interlocked.Increment(ref _staleJobs);
                        continue;
                    }

                    MaterializedVoxelChunk materialized =
                        _materializer.Materialize(snapshot, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    bool ownsPending;
                    lock (_pendingSync)
                        ownsPending = _pending.TryGetValue(request.Chunk, out long pendingRevision) &&
                            pendingRevision == request.SourceRevision;

                    if (!ownsPending || !_world.IsCurrent(snapshot))
                    {
                        RemovePendingIfOwned(request);
                        Interlocked.Increment(ref _staleJobs);
                        continue;
                    }

                    await _readySlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                    bool current = _world.IsCurrent(snapshot);
                    bool published = false;
                    lock (_pendingSync)
                    {
                        ownsPending = _pending.TryGetValue(request.Chunk, out long pendingRevision) &&
                            pendingRevision == request.SourceRevision;
                        if (ownsPending)
                        {
                            _pending.Remove(request.Chunk);
                            if (current)
                            {
                                _readyRevisions[request.Chunk] = request.SourceRevision;
                                _ready.Enqueue(materialized);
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
                    RemovePendingIfOwned(request);
                    _failures.Enqueue(new ChunkMaterializationFailure(
                        request.Chunk, request.SourceRevision, exception.Message));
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

    private void RemovePendingIfOwned(Request request)
    {
        lock (_pendingSync)
        {
            if (_pending.TryGetValue(request.Chunk, out long pendingRevision) &&
                pendingRevision == request.SourceRevision)
                _pending.Remove(request.Chunk);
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
        lock (_pendingSync)
        {
            _residentChunks.Clear();
            _residentLru.Clear();
            _residentBytes = 0;
        }
        _readySlots.Dispose();
        _shutdown.Dispose();
    }
}
