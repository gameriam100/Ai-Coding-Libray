namespace VoxelForge.Engine.World;

public readonly record struct VoxelEdit(int X, int Y, int Z, ushort MaterialId);
public readonly record struct VoxelCellEdit(int X, int Y, int Z, VoxelCell Cell);
public readonly record struct VoxelWorldCoordinate(int X, int Y, int Z);

public sealed class WorldChangeSet
{
    internal WorldChangeSet(long worldRevision, int changedVoxelCount, ChunkRevision[] changedChunks, RegionRevision[] changedRegions)
    {
        WorldRevision = worldRevision;
        ChangedVoxelCount = changedVoxelCount;
        ChangedChunks = Array.AsReadOnly(changedChunks);
        ChangedRegions = Array.AsReadOnly(changedRegions);
    }

    public long WorldRevision { get; }
    public int ChangedVoxelCount { get; }
    public IReadOnlyList<ChunkRevision> ChangedChunks { get; }
    public IReadOnlyList<RegionRevision> ChangedRegions { get; }
    public bool Changed => ChangedVoxelCount != 0 || ChangedChunks.Count != 0;
}

public sealed class VoxelWorldStore
{
    private sealed class ChunkState
    {
        public readonly VoxelCell[] Cells = new VoxelCell[WorldCoordinates.VoxelsPerChunk];
        public int OccupiedCount;
    }

    private readonly object _sync = new();
    private readonly Dictionary<ChunkCoordinate, ChunkState> _chunks = new();
    private readonly Dictionary<ChunkCoordinate, long> _revisionLedger = new();
    private readonly Dictionary<WorldRegionCoordinate, long> _regionRevisionLedger = new();
    private readonly Dictionary<ulong, CustomShapeDescriptor> _shapeDescriptors = new();
    private readonly Dictionary<ChunkCoordinate, Dictionary<ulong, MicroVoxelRegionDescriptor>> _microVoxelRegions = new();
    private long _worldRevision;

    public long WorldRevision
    {
        get { lock (_sync) return _worldRevision; }
    }

    public int MaterializedChunkCount
    {
        get { lock (_sync) return _chunks.Count; }
    }

    public int CustomShapeDescriptorCount
    {
        get { lock (_sync) return _shapeDescriptors.Count; }
    }

    public int MicroVoxelRegionCount
    {
        get
        {
            lock (_sync)
                return _microVoxelRegions.Values.Sum(regions => regions.Count);
        }
    }

    public ushort GetVoxel(int x, int y, int z) => GetCell(x, y, z).MaterialId;

    public VoxelCell GetCell(int x, int y, int z)
    {
        VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(x, y, z);
        lock (_sync)
            return _chunks.TryGetValue(address.Chunk, out ChunkState? chunk)
                ? chunk.Cells[address.Index]
                : VoxelCell.Empty;
    }

    public ushort GetMicroVoxel(int worldX, int worldY, int worldZ)
    {
        int blockX = WorldCoordinates.FloorDiv(worldX, 16);
        int blockY = WorldCoordinates.FloorDiv(worldY, 16);
        int blockZ = WorldCoordinates.FloorDiv(worldZ, 16);
        VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(blockX, blockY, blockZ);
        int localX = WorldCoordinates.FloorMod(worldX, 256);
        int localY = WorldCoordinates.FloorMod(worldY, 256);
        int localZ = WorldCoordinates.FloorMod(worldZ, 256);

        lock (_sync)
        {
            if (!_microVoxelRegions.TryGetValue(address.Chunk, out Dictionary<ulong, MicroVoxelRegionDescriptor>? regions))
                return 0;

            foreach (MicroVoxelRegionDescriptor descriptor in regions.Values)
                if (descriptor.TryGetMaterial(localX, localY, localZ, out ushort materialId))
                    return materialId;

            return 0;
        }
    }

    public long GetChunkRevision(ChunkCoordinate coordinate)
    {
        lock (_sync)
            return _revisionLedger.GetValueOrDefault(coordinate);
    }

    public void RegisterShapeDescriptor(CustomShapeDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_sync)
        {
            if (_shapeDescriptors.TryGetValue(descriptor.Id, out CustomShapeDescriptor? existing))
            {
                if (!ReferenceEquals(existing, descriptor))
                    throw new InvalidOperationException($"Custom shape descriptor {descriptor.Id} is immutable and already registered.");
                return;
            }

            _shapeDescriptors.Add(descriptor.Id, descriptor);
        }
    }

    public bool TryGetShapeDescriptor(ulong id, out CustomShapeDescriptor? descriptor)
    {
        lock (_sync)
            return _shapeDescriptors.TryGetValue(id, out descriptor);
    }

    public WorldChangeSet SetVoxel(int x, int y, int z, ushort materialId) =>
        ApplyEdits([new VoxelEdit(x, y, z, materialId)]);

    public WorldChangeSet SetCell(int x, int y, int z, VoxelCell cell) =>
        ApplyCellEdits([new VoxelCellEdit(x, y, z, cell)]);

    public WorldChangeSet ApplyEdits(IEnumerable<VoxelEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        return ApplyCellEdits(edits.Select(edit => new VoxelCellEdit(
            edit.X, edit.Y, edit.Z,
            edit.MaterialId == 0 ? VoxelCell.Empty : VoxelCell.Solid(edit.MaterialId))));
    }

    public WorldChangeSet ApplyCellEdits(IEnumerable<VoxelCellEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);

        var finalEdits = new Dictionary<VoxelWorldCoordinate, VoxelCell>();
        foreach (VoxelCellEdit edit in edits)
        {
            edit.Cell.Validate();
            finalEdits[new VoxelWorldCoordinate(edit.X, edit.Y, edit.Z)] = edit.Cell;
        }

        lock (_sync)
        {
            if (finalEdits.Count == 0)
                return new WorldChangeSet(_worldRevision, 0, Array.Empty<ChunkRevision>(), Array.Empty<RegionRevision>());

            foreach (VoxelCell cell in finalEdits.Values)
                if (cell.Kind == VoxelCellKind.CustomShape && !_shapeDescriptors.ContainsKey(cell.ShapeDescriptorId))
                    throw new InvalidOperationException($"Custom shape descriptor {cell.ShapeDescriptorId} is not registered.");

            var changedChunks = new HashSet<ChunkCoordinate>();
            int changedVoxelCount = 0;

            foreach (KeyValuePair<VoxelWorldCoordinate, VoxelCell> edit in finalEdits
                .OrderBy(pair => WorldCoordinates.GetChunkAddress(pair.Key.X, pair.Key.Y, pair.Key.Z).Chunk.X)
                .ThenBy(pair => WorldCoordinates.GetChunkAddress(pair.Key.X, pair.Key.Y, pair.Key.Z).Chunk.Y)
                .ThenBy(pair => WorldCoordinates.GetChunkAddress(pair.Key.X, pair.Key.Y, pair.Key.Z).Chunk.Z)
                .ThenBy(pair => WorldCoordinates.GetChunkAddress(pair.Key.X, pair.Key.Y, pair.Key.Z).Index))
            {
                VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(
                    edit.Key.X, edit.Key.Y, edit.Key.Z);

                if (!_chunks.TryGetValue(address.Chunk, out ChunkState? chunk))
                {
                    if (!edit.Value.IsOccupied)
                        continue;

                    chunk = new ChunkState();
                    _chunks.Add(address.Chunk, chunk);
                }

                VoxelCell previous = chunk.Cells[address.Index];
                if (previous == edit.Value)
                    continue;

                chunk.Cells[address.Index] = edit.Value;
                if (!previous.IsOccupied && edit.Value.IsOccupied)
                    chunk.OccupiedCount++;
                else if (previous.IsOccupied && !edit.Value.IsOccupied)
                    chunk.OccupiedCount--;

                changedVoxelCount++;
                changedChunks.Add(address.Chunk);
            }

            if (changedVoxelCount == 0)
                return new WorldChangeSet(_worldRevision, 0, Array.Empty<ChunkRevision>(), Array.Empty<RegionRevision>());

            var revisions = new List<ChunkRevision>(changedChunks.Count);
            foreach (ChunkCoordinate coordinate in changedChunks
                .OrderBy(value => value.X)
                .ThenBy(value => value.Y)
                .ThenBy(value => value.Z))
            {
                revisions.Add(AdvanceChunkRevisionLocked(coordinate));
                RemoveChunkIfEmptyLocked(coordinate);
            }

            RegionRevision[] regionRevisions = AdvanceRegionRevisionsLocked(changedChunks);
            _worldRevision = checked(_worldRevision + 1);
            return new WorldChangeSet(_worldRevision, changedVoxelCount, revisions.ToArray(), regionRevisions);
        }
    }

    public WorldChangeSet SetMicroVoxelRegion(MicroVoxelRegionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_sync)
        {
            if (!_microVoxelRegions.TryGetValue(descriptor.OwnerChunk, out Dictionary<ulong, MicroVoxelRegionDescriptor>? regions))
                _microVoxelRegions.Add(descriptor.OwnerChunk, regions = new Dictionary<ulong, MicroVoxelRegionDescriptor>());

            foreach (MicroVoxelRegionDescriptor existing in regions.Values)
            {
                if (existing.Id != descriptor.Id && Overlaps(existing.Bounds, descriptor.Bounds))
                    throw new InvalidOperationException("Microvoxel descriptors in one chunk may not overlap.");
            }

            if (regions.TryGetValue(descriptor.Id, out MicroVoxelRegionDescriptor? previous) &&
                ReferenceEquals(previous, descriptor))
                return new WorldChangeSet(_worldRevision, 0, Array.Empty<ChunkRevision>(), Array.Empty<RegionRevision>());

            regions[descriptor.Id] = descriptor;
            if (!_chunks.ContainsKey(descriptor.OwnerChunk))
                _chunks.Add(descriptor.OwnerChunk, new ChunkState());

            ChunkRevision chunkRevision = AdvanceChunkRevisionLocked(descriptor.OwnerChunk);
            RegionRevision regionRevision = AdvanceRegionRevisionLocked(WorldRegionCoordinate.FromChunk(descriptor.OwnerChunk));
            _worldRevision = checked(_worldRevision + 1);
            return new WorldChangeSet(_worldRevision, 0, [chunkRevision], [regionRevision]);
        }
    }

    public WorldChangeSet RemoveMicroVoxelRegion(ChunkCoordinate ownerChunk, ulong descriptorId)
    {
        lock (_sync)
        {
            if (!_microVoxelRegions.TryGetValue(ownerChunk, out Dictionary<ulong, MicroVoxelRegionDescriptor>? regions) ||
                !regions.Remove(descriptorId))
                return new WorldChangeSet(_worldRevision, 0, Array.Empty<ChunkRevision>(), Array.Empty<RegionRevision>());

            if (regions.Count == 0)
                _microVoxelRegions.Remove(ownerChunk);

            ChunkRevision chunkRevision = AdvanceChunkRevisionLocked(ownerChunk);
            RegionRevision regionRevision = AdvanceRegionRevisionLocked(WorldRegionCoordinate.FromChunk(ownerChunk));
            RemoveChunkIfEmptyLocked(ownerChunk);
            _worldRevision = checked(_worldRevision + 1);
            return new WorldChangeSet(_worldRevision, 0, [chunkRevision], [regionRevision]);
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

    public WorldRegionSnapshot CaptureRegionSnapshot(WorldRegionCoordinate coordinate)
    {
        lock (_sync)
        {
            VoxelChunkSnapshot[] chunks = _chunks.Keys
                .Where(chunk => WorldRegionCoordinate.FromChunk(chunk) == coordinate)
                .OrderBy(chunk => chunk.X)
                .ThenBy(chunk => chunk.Y)
                .ThenBy(chunk => chunk.Z)
                .Select(CaptureSnapshotLocked)
                .ToArray();

            return new WorldRegionSnapshot(
                coordinate,
                _regionRevisionLedger.GetValueOrDefault(coordinate),
                chunks);
        }
    }

    public bool IsCurrent(WorldRegionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
            return _regionRevisionLedger.GetValueOrDefault(snapshot.Coordinate) == snapshot.Revision;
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
        VoxelCell[] cells = _chunks.TryGetValue(coordinate, out ChunkState? chunk)
            ? (VoxelCell[])chunk.Cells.Clone()
            : new VoxelCell[WorldCoordinates.VoxelsPerChunk];

        var shapeIds = new HashSet<ulong>();
        foreach (VoxelCell cell in cells)
            if (cell.Kind == VoxelCellKind.CustomShape)
                shapeIds.Add(cell.ShapeDescriptorId);

        CustomShapeDescriptor[] shapes = shapeIds
            .OrderBy(id => id)
            .Select(id => _shapeDescriptors.TryGetValue(id, out CustomShapeDescriptor? descriptor)
                ? descriptor
                : throw new InvalidOperationException($"Chunk {coordinate} references missing shape descriptor {id}."))
            .ToArray();

        MicroVoxelRegionDescriptor[] microRegions =
            _microVoxelRegions.TryGetValue(coordinate, out Dictionary<ulong, MicroVoxelRegionDescriptor>? regions)
                ? regions.Values.OrderBy(value => value.Id).ToArray()
                : Array.Empty<MicroVoxelRegionDescriptor>();

        bool hasData = (chunk?.OccupiedCount ?? 0) > 0 || microRegions.Length > 0;
        return new VoxelChunkSnapshot(coordinate, revision, cells, hasData, shapes, microRegions);
    }

    private ChunkRevision AdvanceChunkRevisionLocked(ChunkCoordinate coordinate)
    {
        long revision = checked(_revisionLedger.GetValueOrDefault(coordinate) + 1);
        _revisionLedger[coordinate] = revision;
        return new ChunkRevision(coordinate, revision);
    }

    private RegionRevision[] AdvanceRegionRevisionsLocked(IEnumerable<ChunkCoordinate> changedChunks) =>
        changedChunks
            .Select(WorldRegionCoordinate.FromChunk)
            .Distinct()
            .OrderBy(region => region.X)
            .ThenBy(region => region.Y)
            .ThenBy(region => region.Z)
            .Select(AdvanceRegionRevisionLocked)
            .ToArray();

    private RegionRevision AdvanceRegionRevisionLocked(WorldRegionCoordinate coordinate)
    {
        long revision = checked(_regionRevisionLedger.GetValueOrDefault(coordinate) + 1);
        _regionRevisionLedger[coordinate] = revision;
        return new RegionRevision(coordinate, revision);
    }

    private void RemoveChunkIfEmptyLocked(ChunkCoordinate coordinate)
    {
        if (!_chunks.TryGetValue(coordinate, out ChunkState? chunk) || chunk.OccupiedCount != 0)
            return;
        if (_microVoxelRegions.TryGetValue(coordinate, out Dictionary<ulong, MicroVoxelRegionDescriptor>? regions) &&
            regions.Count != 0)
            return;
        _chunks.Remove(coordinate);
    }

    private static bool Overlaps(MicroVoxelBounds a, MicroVoxelBounds b) =>
        a.MinX <= b.MaxX && a.MaxX >= b.MinX &&
        a.MinY <= b.MaxY && a.MaxY >= b.MinY &&
        a.MinZ <= b.MaxZ && a.MaxZ >= b.MinZ;
}
