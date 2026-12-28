using System.Numerics;
using VoxelForge.Engine.Editing;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Hosting;

internal sealed class EngineEditor(EngineContext context)
{
    private const int HistoryLimit = 256;

    private readonly WorldEditService _service = new(context.World, context.Representations);
    private readonly LinkedList<(VoxelCellEdit[] Before, VoxelCellEdit[] After)> _undo = [];
    private readonly Stack<(VoxelCellEdit[] Before, VoxelCellEdit[] After)> _redo = new();

    internal Dictionary<string, long> Refusals { get; } = [];

    internal WorldEditResult Apply(IReadOnlyList<VoxelCellEdit> edits)
    {
        VoxelCellEdit[] after = edits.ToArray();
        VoxelCellEdit[] before = after
            .Select(edit => new VoxelCellEdit(edit.X, edit.Y, edit.Z, context.World.GetCell(edit.X, edit.Y, edit.Z)))
            .ToArray();
        WorldEditResult result = Commit(after);
        if (result.Accepted && result.ChangeSet is { Changed: true })
        {
            _undo.AddLast((before, after));
            if (_undo.Count > HistoryLimit)
                _undo.RemoveFirst();
            _redo.Clear();
        }
        return result;
    }

    internal WorldEditResult Undo()
    {
        if (_undo.Last is not { } last)
            return new WorldEditResult(false, null, "Nothing to undo.");
        WorldEditResult result = Commit(last.Value.Before);
        if (result.Accepted)
        {
            _redo.Push(last.Value);
            _undo.RemoveLast();
        }
        return result;
    }

    internal WorldEditResult Redo()
    {
        if (!_redo.TryPeek(out var entry))
            return new WorldEditResult(false, null, "Nothing to redo.");
        WorldEditResult result = Commit(entry.After);
        if (result.Accepted)
            _undo.AddLast(_redo.Pop());
        return result;
    }

    private WorldEditResult Commit(VoxelCellEdit[] edits)
    {
        WorldEditResult result = _service.TryApplyBatch(edits.Select(edit => new WorldEditCommand(
            edit.X, edit.Y, edit.Z, edit.Cell,
            EngineContext.Distance(context.Viewer, new Vector3(edit.X, edit.Y, edit.Z), 1f))));
        if (!result.Accepted)
            Refusals[result.RefusalReason] = Refusals.GetValueOrDefault(result.RefusalReason) + 1;
        return result;
    }
}