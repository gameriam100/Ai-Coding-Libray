using System.IO;

namespace VoxelForge.Native;

public partial class MainWindow
{
    /// <summary>
    /// Shared runtime material palette for whole-block and microvoxel storage.
    /// Numeric IDs are session-local; project and autosave data continue to use
    /// stable BlockDefinition.Id strings.
    /// </summary>
    private sealed class VoxelMaterialRegistry
    {
        private readonly Dictionary<string, ushort> _idByBlockId = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ushort, BlockDefinition> _blockById = new();

        public VoxelMaterialRegistry(IReadOnlyList<BlockDefinition> blocks)
        {
            ArgumentNullException.ThrowIfNull(blocks);
            foreach (BlockDefinition block in blocks)
                Register(block);
        }

        public ushort Register(BlockDefinition block)
        {
            ArgumentNullException.ThrowIfNull(block);
            if (_idByBlockId.TryGetValue(block.Id, out ushort existing))
                return existing;
            if (_blockById.Count >= ushort.MaxValue)
                throw new InvalidOperationException("The material registry has reached its 16-bit ID capacity.");

            ushort id = checked((ushort)(_blockById.Count + 1));
            _idByBlockId.Add(block.Id, id);
            _blockById.Add(id, block);
            return id;
        }

        public ushort GetId(BlockDefinition block)
        {
            ArgumentNullException.ThrowIfNull(block);
            return GetId(block.Id);
        }

        public ushort GetId(string blockId)
        {
            if (string.IsNullOrWhiteSpace(blockId) || !_idByBlockId.TryGetValue(blockId, out ushort id))
                throw new ArgumentException($"Material '{blockId}' is not registered.", nameof(blockId));
            return id;
        }

        public bool TryGetId(string blockId, out ushort id) =>
            _idByBlockId.TryGetValue(blockId, out id);

        /// <summary>Block ids indexed by material id; entry 0 (air) is empty.</summary>
        public string[] CaptureIds()
        {
            var ids = new string[_blockById.Count + 1];
            ids[0] = "";
            foreach ((ushort id, BlockDefinition block) in _blockById) ids[id] = block.Id;
            return ids;
        }

        public BlockDefinition GetBlock(ushort id) =>
            _blockById.TryGetValue(id, out BlockDefinition? block)
                ? block
                : throw new InvalidDataException($"Unknown runtime material ID: {id}.");

        public bool TryGetBlock(ushort id, out BlockDefinition? block) =>
            _blockById.TryGetValue(id, out block);
    }
}
