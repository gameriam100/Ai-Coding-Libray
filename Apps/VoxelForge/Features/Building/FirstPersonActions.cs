namespace VoxelForge.Native;

public partial class MainWindow
{
    private void CycleSelectedBlock(int step)
    {
        var blocks = _blocks
            .Where(block => block.Category == SelectedBlock.Category && !block.IsDeleted && !block.IsHidden)
            .ToList();
        if (blocks.Count == 0) return;

        int index = Math.Max(0, blocks.FindIndex(block => block.Id == SelectedBlock.Id));
        BlockDefinition next = blocks[(index + step + blocks.Count) % blocks.Count];
        SelectBlock(next.Id);
        ShowStatus($"Selected {next.Name}.");
    }
}
