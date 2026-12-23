using System.Windows;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private const double HoldRepeatSeconds = 0.25;
    private long _lastHoldActionTimestamp;

    private bool UsesHoldRepeat =>
        FirstPersonActionRules.UsesHoldRepeat(
            _isInteractive, _interactiveMenuOpen, _smallBlocksMode, _brushMode,
            IsSelectionToolActive());

    private void RepeatHeldAction(bool placing)
    {
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_lastHoldActionTimestamp).TotalSeconds < HoldRepeatSeconds)
            return;

        Point aim = RendererViewportCenter;
        HitInfo? hit = GetHit(aim);
        if (hit is null || (!placing && hit.IsFloor)) return;

        Cell? target = placing ? ResolvePlaceTarget(aim, hit) : hit.Cell;
        if (target is Cell cell)
            BeginVoxelStroke(placing, hit, cell, aim);
    }

    private void CycleSelectedBlock(int step)
    {
        var blocks = _blocks
            .Where(block => block.Category == SelectedBlock.Category && !block.IsDeleted)
            .ToList();
        if (blocks.Count == 0) return;

        int index = Math.Max(0, blocks.FindIndex(block => block.Id == SelectedBlock.Id));
        BlockDefinition next = blocks[(index + step + blocks.Count) % blocks.Count];
        SelectBlock(next.Id);
        ShowStatus($"Selected {next.Name}.");
    }
}
