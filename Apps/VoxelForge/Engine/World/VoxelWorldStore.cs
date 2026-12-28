namespace VoxelForge.Native.Engine.World;

public readonly record struct VoxelEdit(int X, int Y, int Z, ushort MaterialId);

public readonly record struct VoxelWorldCoordinate(int X, int Y, int Z);

public sealed class WorldChangeSet
{
    internal WorldChangeSet(long worldRevision, int changedVoxelCount, ChunkRevision[] changedChunks)
    {
        WorldRevision = worldRevision;
        ChangedVoxelCount = changedVoxelCount;
        ChangedChunks = Array.AsReadOnly(changedChunks);
    }

    public long WorldRevision { get; }
    public int ChangedVoxelCount { get; }
    public IReadOnlyList<ChunkRevision> ChangedChunks { get; }
    public bool Changed => ChangedVoxelCount != 0;
}

public sealed class VoxelWorldStore
{
    private sealed class ChunkState
    {
        public readonly ushort[] Voxels = new ushort[WorldCoordinates.VoxelsPerChunk];
        public int OccupiedCount;
    }

    private readonly object _sync = new();
    private readonly Dictionary<ChunkCoordinate, ChunkState> _chunks = new();
    private readonly Dictionary<ChunkCoordinate, long> _revisionLedger = new();
    private long _worldRevision;

    public long WorldRevision
    {
        get { lock (_sync) return _worldRevision; }
    }

    public int MaterializedChunkCount
    {
        get { lock (_sync) return _chunks.Count; }
    }

    public ushort GetVoxel(int x, int y, int z)
    {
        VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(x, y, z);
        lock (_sync)
            return _chunks.TryGetValue(address.Chunk, out ChunkState? chunk)
                ? chunk.Voxels[address.Index]
                : (ushort)0;
    }

    public long GetChunkRevision(ChunkCoordinate coordinate)
    {
        lock (_sync)
            return _revisionLedger.GetValueOrDefault(coordinate);
    }

    public WorldChangeSet SetVoxel(int x, int y, int z, ushort materialId) =>
        ApplyEdits([new VoxelEdit(x, y, z, materialId)]);

    public WorldChangeSet ApplyEdits(IEnumerable<VoxelEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);

        var finalEdits = new Dictionary<VoxelWorldCoordinate, ushort>();
        foreach (VoxelEdit edit in edits)
            finalEdits[new VoxelWorldCoordinate(edit.X, edit.Y, edit.Z)] = edit.MaterialId;

        lock (_sync)
        {
            if (finalEdits.Count == 0)
                return new WorldChangeSet(_worldRevision, 0, Array.Empty<ChunkRevision>());

            var changedChunks = new HashSet<ChunkCoordinate>();
            int changedVoxelCount = 0;

            foreach (KeyValuePair<VoxelWorldCoordinate, ushort> edit in finalEdits
                .OrderBy(pair => WorldCoordinates.GetChunkAddress(
                    pair.Key.X, pair.Key.Y, pair.Key.Z).Chunk.X)
                .ThenBy(pair => WorldCoordinates.GetChunkAddress(
                    pair.Key.X, pair.Key.Y, pair.Key.Z).Chunk.Y)
                .ThenBy(pair => WorldCoordinates.GetChunkAddress(
                    pair.Key.X, pair.Key.Y, pair.Key.Z).Chunk.Z)
                .ThenBy(pair => WorldCoordinates.GetChunkAddress(
                    pair.Key.X, pair.Key.Y, pair.Key.Z).Index))
            {
                VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(
                    edit.Key.X, edit.Key.Y, edit.Key.Z);

                if (!_chunks.TryGetValue(address.Chunk, out ChunkState? chunk))
                {
                    if (edit.Value == 0)
                        continue;

                    chunk = new ChunkState();
                    _chunks.Add(address.Chunk, chunk);
                }

                ushort previous = chunk.Voxels[address.Index];
                if (previous == edit.Value)
                    continue;

                chunk.Voxels[address.Index] = edit.Value;
                if (previous == 0 && edit.Value != 0)
                    chunk.OccupiedCount++;
                else if (previous != 0 && edit.Value == 0)
                    chunk.OccupiedCount--;

                changedVoxelCount++;
                changedChunks.Add(address.Chunk);
            }

            if (changedVoxelCount == 0)
                return new WorldChangeSet(_worldRevision, 0, Array.Empty<ChunkRevision>());

            var revisions = new List<ChunkRevision>(changedChunks.Count);
            foreach (ChunkCoordinate coordinate in changedChunks
                .OrderBy(value => value.X)
                .ThenBy(value => value.Y)
                .ThenBy(value => value.Z))
            {
                long revision = checked(_revisionLedger.GetValueOrDefault(coordinate) + 1);
                _revisionLedger[coordinate] = revision;

                if (_chunks.TryGetValue(coordinate, out ChunkState? chunk))
                {
                    if (chunk.OccupiedCount == 0)
                        _chunks.Remove(coordinate);
                }

                revisions.Add(new ChunkRevision(coordinate, revision));
            }

            _worldRevision = checked(_worldRevision + 1);
            return new WorldChangeSet(_worldRevision, changedVoxelCount, revisions.ToArray());
        }
    }

    public VoxelChunkSnapshot CaptureSnapshot(ChunkCoordinate coordinate)
    {
        lock (_sync)
            return CaptureSnapshotLocked(coordinate);
    }

    public IReadOnlyList<VoxelChunkSnapshot> CaptureSnapshots(IEnumerable<ChunkCoordinate> coordinates)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        ChunkCoordinate[] ordered = coordinates
            .Distinct()
            .OrderBy(value => value.X)
            .ThenBy(value => value.Y)
            .ThenBy(value => value.Z)
            .ToArray();

        lock (_sync)
            return ordered.Select(CaptureSnapshotLocked).ToArray();
    }

    public bool IsCurrent(VoxelChunkSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
            return _revisionLedger.GetValueOrDefault(snapshot.Coordinate) == snapshot.Revision;
    }

    public bool AreCurrent(IEnumerable<ChunkRevision> revisions)
    {
        ArgumentNullException.ThrowIfNull(revisions);
        ChunkRevision[] expected = revisions.ToArray();
        lock (_sync)
        {
            foreach (ChunkRevision revision in expected)
                if (_revisionLedger.GetValueOrDefault(revision.Coordinate) != revision.Revision)
                    return false;
            return true;
        }
    }

    private VoxelChunkSnapshot CaptureSnapshotLocked(ChunkCoordinate coordinate)
    {
        long revision = _revisionLedger.GetValueOrDefault(coordinate);
        if (_chunks.TryGetValue(coordinate, out ChunkState? chunk))
            return new VoxelChunkSnapshot(coordinate, revision, (ushort[])chunk.Voxels.Clone(), true);

        return new VoxelChunkSnapshot(
            coordinate,
            revision,
            new ushort[WorldCoordinates.VoxelsPerChunk],
            false);
    }
}
