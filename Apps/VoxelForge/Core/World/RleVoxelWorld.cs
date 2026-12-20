using System.IO;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private sealed class RleVoxelWorld : IEnumerable<KeyValuePair<Cell, BlockDefinition>>
    {
        private readonly RleVoxelStorage _storage = new();
        private readonly Dictionary<string, ushort> _typeByBlockId = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ushort, BlockDefinition> _blockByType = new();

        public RleVoxelWorld(IReadOnlyList<BlockDefinition> blocks)
        {
            for (int index = 0; index < blocks.Count; index++)
            {
                ushort type = checked((ushort)(index + 1));
                BlockDefinition block = blocks[index];
                if (!_typeByBlockId.TryAdd(block.Id, type))
                    throw new InvalidOperationException($"Duplicate block ID in registry: {block.Id}");
                _blockByType.Add(type, block);
            }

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
            if (type != 0 && _blockByType.TryGetValue(type, out BlockDefinition? block) && block is not null)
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
        }

        public Snapshot CaptureSnapshot() => new(_storage.Clone(), _blockByType);

        public void RestoreSnapshot(Snapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            _storage.CopyFrom(snapshot.Storage);
        }

        public void Clear() => _storage.Clear();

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

        public void Add(KeyValuePair<Cell, BlockDefinition> item) => Add(item.Key, item.Value);

        public bool Contains(KeyValuePair<Cell, BlockDefinition> item) =>
            TryGetValue(item.Key, out BlockDefinition block) &&
            string.Equals(block.Id, item.Value.Id, StringComparison.OrdinalIgnoreCase);

        public void CopyTo(KeyValuePair<Cell, BlockDefinition>[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            if (arrayIndex < 0 || arrayIndex > array.Length)
                throw new ArgumentOutOfRangeException(nameof(arrayIndex));
            if (array.Length - arrayIndex < Count)
                throw new ArgumentException("The destination array is too small.", nameof(array));

            foreach (KeyValuePair<Cell, BlockDefinition> pair in this)
                array[arrayIndex++] = pair;
        }

        public bool Remove(KeyValuePair<Cell, BlockDefinition> item) =>
            Contains(item) && Remove(item.Key);

        public IEnumerator<KeyValuePair<Cell, BlockDefinition>> GetEnumerator()
        {
            foreach (RleStoredVoxel voxel in _storage.EnumerateVoxels())
            {
                if (!_blockByType.TryGetValue(voxel.VoxelType, out BlockDefinition? block) || block is null)
                    throw new InvalidDataException($"Unknown runtime voxel type: {voxel.VoxelType}");

                yield return new KeyValuePair<Cell, BlockDefinition>(
                    new Cell(voxel.X, voxel.Y, voxel.Z),
                    block);
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private ushort GetTypeId(BlockDefinition block)
        {
            if (_typeByBlockId.TryGetValue(block.Id, out ushort type))
                return type;

            throw new ArgumentException($"Block '{block.Id}' is not registered in this world.", nameof(block));
        }

        public sealed class Snapshot : IEnumerable<KeyValuePair<Cell, BlockDefinition>>
        {
            private readonly IReadOnlyDictionary<ushort, BlockDefinition> _blockByType;

            internal Snapshot(RleVoxelStorage storage, IReadOnlyDictionary<ushort, BlockDefinition> blockByType)
            {
                Storage = storage;
                _blockByType = blockByType;
            }

            internal RleVoxelStorage Storage { get; }

            public int Count => checked((int)Storage.StoredVoxelCount);

            public bool ContainsKey(Cell key) => Storage.GetVoxelType(key.X, key.Y, key.Z) != 0;

            public bool TryGetValue(Cell key, out BlockDefinition value)
            {
                ushort type = Storage.GetVoxelType(key.X, key.Y, key.Z);
                if (type != 0 && _blockByType.TryGetValue(type, out BlockDefinition? block) && block is not null)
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
                    if (!_blockByType.TryGetValue(voxel.VoxelType, out BlockDefinition? block) || block is null)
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
