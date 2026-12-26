using System.IO;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private sealed class RleVoxelWorld : IEnumerable<KeyValuePair<Cell, BlockDefinition>>
    {
        private readonly RleVoxelStorage _storage = new();
        private readonly VoxelMaterialRegistry _materials;

        public event Action? DataReplaced;
        public RleVoxelStorage Storage => _storage;

        public RleVoxelWorld(VoxelMaterialRegistry materials)
        {
            _materials = materials ?? throw new ArgumentNullException(nameof(materials));
        }

        public BlockDefinition this[Cell key]
        {
            get
            {
                if (TryGetValue(key, out BlockDefinition block))
                    return block;
                throw new KeyNotFoundException($"No voxel exists at ({key.X}, {key.Y}, {key.Z}).");
            }
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                _storage.SetVoxelType(key.X, key.Y, key.Z, GetTypeId(value));
            }
        }

        public int Count => checked((int)_storage.StoredVoxelCount);

        public void RegisterBlock(BlockDefinition block)
        {
            ArgumentNullException.ThrowIfNull(block);
            _materials.Register(block);
        }

        public IEnumerable<Cell> EnumerateCells()
        {
            foreach (KeyValuePair<Cell, BlockDefinition> pair in this)
                yield return pair.Key;
        }

        public IEnumerable<BlockDefinition> EnumerateBlocks()
        {
            foreach (KeyValuePair<Cell, BlockDefinition> pair in this)
                yield return pair.Value;
        }

        public bool ContainsKey(Cell key) => _storage.GetVoxelType(key.X, key.Y, key.Z) != 0;

        public bool Remove(Cell key)
        {
            if (!ContainsKey(key)) return false;
            return _storage.SetVoxelType(key.X, key.Y, key.Z, 0);
        }

        public bool TryGetValue(Cell key, out BlockDefinition value)
        {
            ushort type = _storage.GetVoxelType(key.X, key.Y, key.Z);
            if (type != 0 && _materials.TryGetBlock(type, out BlockDefinition? block) && block is not null)
            {
                value = block;
                return true;
            }

            value = null!;
            return false;
        }

        public int SetVerticalSpan(int x, int z, int startY, int length, BlockDefinition? block) =>
            _storage.SetVoxelSpan(x, z, startY, length, block is null ? (ushort)0 : GetTypeId(block));

        public int GetSurfaceHeight(int x, int z, int maxYExclusive) =>
            _storage.GetSurfaceHeight(x, z, maxYExclusive);

        public IReadOnlyList<RleSurfaceTransition> GetColumnTransitions(int x, int z, int minY, int maxYExclusive) =>
            _storage.GetColumnTransitions(x, z, minY, maxYExclusive);

        public IEnumerable<RleVoxelSpan> EnumerateSpans() => _storage.EnumerateSpans();

        public IEnumerable<RleVoxelColumnAddress> EnumerateOccupiedColumnsInRegion(
            int minX, int maxX, int minY, int maxYExclusive, int minZ, int maxZ) =>
            _storage.EnumerateOccupiedColumnsInRegion(minX, maxX, minY, maxYExclusive, minZ, maxZ);

        public RleVoxelSpan[] CaptureOccupiedSpansInColumn(int x, int z, int minY, int maxYExclusive) =>
            _storage.CaptureOccupiedSpansInColumn(x, z, minY, maxYExclusive);

        public IEnumerable<RleVoxelSpan> EnumerateOccupiedSpansInRegion(
            int minX, int maxX, int minY, int maxYExclusive, int minZ, int maxZ) =>
            _storage.EnumerateOccupiedSpansInRegion(minX, maxX, minY, maxYExclusive, minZ, maxZ);

        public ushort GetVoxelType(Cell cell) => _storage.GetVoxelType(cell.X, cell.Y, cell.Z);

        public void SetBiomeValue(int x, int z, ushort biomeId) =>
            _storage.SetBiomeValue(x, z, biomeId);

        public bool TryGetBiomeValue(int x, int z, out ushort biomeId) =>
            _storage.TryGetBiomeValue(x, z, out biomeId);

        public int SetMany(IEnumerable<KeyValuePair<Cell, BlockDefinition>> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            return _storage.SetVoxelTypes(ToStoredVoxels(values));
        }

        public int RemoveMany(IEnumerable<Cell> cells)
        {
            ArgumentNullException.ThrowIfNull(cells);
            return _storage.SetVoxelTypes(ToAirUpdates(cells));
        }

        public void ReplaceAll(IEnumerable<KeyValuePair<Cell, BlockDefinition>> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            _storage.Clear();
            SetMany(values);
            DataReplaced?.Invoke();
        }

        public IReadOnlyList<AutosaveChunkSnapshot> CaptureAutosaveChunkSnapshots(bool includeAll)
        {
            return _storage.CaptureDirtyChunkSnapshots(includeAll)
                .Select(chunk => new AutosaveChunkSnapshot(
                    chunk.Key, chunk.X, chunk.Section, chunk.Z, chunk.Version,
                    chunk.Spans.Select(span => new AutosaveVoxelSpan(
                        span.X, span.Z, span.StartY, span.Length,
                        _materials.TryGetBlock(span.VoxelType, out BlockDefinition? block) && block is not null ? block.Id : throw new InvalidDataException($"Unknown runtime voxel type: {span.VoxelType}")))
                    .ToArray()))
                .ToArray();
        }

        public void AcknowledgeAutosaveChunks(IReadOnlyList<AutosaveChunkSnapshot> snapshots)
        {
            _storage.AcknowledgeDirtyChunkSnapshots(snapshots.Select(snapshot =>
                new RleChunkSnapshot(snapshot.Key, snapshot.X, snapshot.Section, snapshot.Z, snapshot.Version, Array.Empty<RleVoxelSpan>())));
        }

        public void AcknowledgeAllChanges() => _storage.AcknowledgeAllChanges();

        public sealed record AutosaveVoxelSpan(int X, int Z, int StartY, int Length, string BlockId);
        public sealed record AutosaveChunkSnapshot(string Key, int X, int Section, int Z, long Version, AutosaveVoxelSpan[] Spans);

        public Snapshot CaptureSnapshot() => new(_storage.Clone(), _materials);

        public void RestoreSnapshot(Snapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            _storage.CopyFrom(snapshot.Storage);
            DataReplaced?.Invoke();
        }

        public void Clear()
        {
            _storage.Clear();
            DataReplaced?.Invoke();
        }

        public bool Validate(out string error) => _storage.Validate(out error);

        private IEnumerable<RleStoredVoxel> ToStoredVoxels(IEnumerable<KeyValuePair<Cell, BlockDefinition>> values)
        {
            foreach (KeyValuePair<Cell, BlockDefinition> pair in values)
                yield return new RleStoredVoxel(pair.Key.X, pair.Key.Y, pair.Key.Z, GetTypeId(pair.Value));
        }

        private static IEnumerable<RleStoredVoxel> ToAirUpdates(IEnumerable<Cell> cells)
        {
            foreach (Cell cell in cells)
                yield return new RleStoredVoxel(cell.X, cell.Y, cell.Z, 0);
        }

        public IEnumerator<KeyValuePair<Cell, BlockDefinition>> GetEnumerator()
        {
            foreach (RleStoredVoxel voxel in _storage.EnumerateVoxels())
            {
                if (!_materials.TryGetBlock(voxel.VoxelType, out BlockDefinition? block) || block is null)
                    throw new InvalidDataException($"Unknown runtime voxel type: {voxel.VoxelType}");

                yield return new KeyValuePair<Cell, BlockDefinition>(
                    new Cell(voxel.X, voxel.Y, voxel.Z),
                    block);
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private ushort GetTypeId(BlockDefinition block) => _materials.GetId(block);

        public sealed class Snapshot : IEnumerable<KeyValuePair<Cell, BlockDefinition>>
        {
            private readonly VoxelMaterialRegistry _materials;

            internal Snapshot(RleVoxelStorage storage, VoxelMaterialRegistry materials)
            {
                Storage = storage;
                _materials = materials;
            }

            internal RleVoxelStorage Storage { get; }

            public int Count => checked((int)Storage.StoredVoxelCount);

            public IReadOnlyList<AutosaveChunkSnapshot> CaptureAutosaveChunkSnapshots(bool includeAll)
            {
                return Storage.CaptureDirtyChunkSnapshots(includeAll)
                    .Select(chunk => new AutosaveChunkSnapshot(
                        chunk.Key, chunk.X, chunk.Section, chunk.Z, chunk.Version,
                        chunk.Spans.Select(span => new AutosaveVoxelSpan(
                            span.X, span.Z, span.StartY, span.Length,
                            _materials.TryGetBlock(span.VoxelType, out BlockDefinition? block) && block is not null
                                ? block.Id
                                : throw new InvalidDataException($"Unknown runtime voxel type: {span.VoxelType}")))
                        .ToArray()))
                    .ToArray();
            }

            public bool ContainsKey(Cell key) => Storage.GetVoxelType(key.X, key.Y, key.Z) != 0;

            public IEnumerable<BlockSpan> EnumerateSpans()
            {
                foreach (RleVoxelSpan span in Storage.EnumerateSpans())
                {
                    if (!_materials.TryGetBlock(span.VoxelType, out BlockDefinition? block) || block is null)
                        throw new InvalidDataException($"Unknown runtime voxel type: {span.VoxelType}");
                    yield return new BlockSpan(span.X, span.Z, span.StartY, span.Length, block.Id);
                }
            }

            public sealed record BlockSpan(int X, int Z, int StartY, int Length, string BlockId);

            public bool TryGetValue(Cell key, out BlockDefinition value)
            {
                ushort type = Storage.GetVoxelType(key.X, key.Y, key.Z);
                if (type != 0 && _materials.TryGetBlock(type, out BlockDefinition? block) && block is not null)
                {
                    value = block;
                    return true;
                }

                value = null!;
                return false;
            }

            public IEnumerator<KeyValuePair<Cell, BlockDefinition>> GetEnumerator()
            {
                foreach (RleStoredVoxel voxel in Storage.EnumerateVoxels())
                {
                    if (!_materials.TryGetBlock(voxel.VoxelType, out BlockDefinition? block) || block is null)
                        throw new InvalidDataException($"Unknown runtime voxel type: {voxel.VoxelType}");

                    yield return new KeyValuePair<Cell, BlockDefinition>(
                        new Cell(voxel.X, voxel.Y, voxel.Z),
                        block);
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

    }
}
