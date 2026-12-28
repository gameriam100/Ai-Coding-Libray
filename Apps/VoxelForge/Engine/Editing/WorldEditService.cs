using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Editing;

public readonly record struct WorldEditCommand(
    int X,
    int Y,
    int Z,
    VoxelCell Cell,
    float TargetDistanceBlocks);

public readonly record struct WorldEditResult(
    bool Accepted,
    WorldChangeSet? ChangeSet,
    string RefusalReason);

public sealed class WorldEditService
{
    private readonly VoxelWorldStore _world;
    private readonly RegionRepresentationManager _representations;

    public WorldEditService(VoxelWorldStore world, RegionRepresentationManager representations)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _representations = representations ?? throw new ArgumentNullException(nameof(representations));
    }

    public WorldEditResult TryApply(WorldEditCommand command) =>
        TryApplyBatch([command]);

    public WorldEditResult TryApplyBatch(IEnumerable<WorldEditCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        WorldEditCommand[] editArray = commands.ToArray();
        if (editArray.Length == 0)
            return new WorldEditResult(false, null, "No edits were supplied.");

        foreach (WorldEditCommand command in editArray)
            command.Cell.Validate();

        var gates = editArray.Select(command =>
        {
            VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(command.X, command.Y, command.Z);
            return (WorldRegionCoordinate.FromChunk(address.Chunk), command.TargetDistanceBlocks);
        }).ToArray();

        bool accepted = _representations.TryExecuteEdits(
            gates,
            () => _world.ApplyCellEdits(editArray.Select(command =>
                new VoxelCellEdit(command.X, command.Y, command.Z, command.Cell))),
            out WorldChangeSet changeSet,
            out string refusalReason);

        return accepted
            ? new WorldEditResult(true, changeSet, string.Empty)
            : new WorldEditResult(false, null, refusalReason);
    }
}
