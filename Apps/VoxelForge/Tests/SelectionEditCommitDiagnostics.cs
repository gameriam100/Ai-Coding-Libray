namespace VoxelForge.Native;

[RegressionSuite]
internal static class SelectionEditCommitDiagnostics
{
    public static void RunAll()
    {
        if (SelectionEditCommitRules.HasChanges(0, 0, 0))
            throw new InvalidOperationException("A no-op selection operation must not create an undo entry or schedule an autosave.");

        if (!SelectionEditCommitRules.HasChanges(0, 1, 0))
            throw new InvalidOperationException("Removing compressed cells outside the resident render window is still a world-data change.");

        if (!SelectionEditCommitRules.HasChanges(0, 4096, 0))
            throw new InvalidOperationException("Removing one compressed page must commit even when no render chunk is currently resident.");

        if (!SelectionEditCommitRules.HasChanges(1, 0, 0))
            throw new InvalidOperationException("A changed resident chunk must commit the selection snapshot.");

        if (!SelectionEditCommitRules.HasChanges(0, 0, 1))
            throw new InvalidOperationException("A custom-shape placement must commit the selection snapshot.");

        if (!SelectionEditCommitRules.HasChanges(2, 4096, 3))
            throw new InvalidOperationException("Mixed full-block, materialized, and compressed selection edits must commit as one transaction.");

        ThrowsArgumentOutOfRange(() => SelectionEditCommitRules.HasChanges(-1, 0, 0), "negative dirty chunk count");
        ThrowsArgumentOutOfRange(() => SelectionEditCommitRules.HasChanges(0, -1, 0), "negative removed microcell count");
        ThrowsArgumentOutOfRange(() => SelectionEditCommitRules.HasChanges(0, 0, -1), "negative custom-shape placement count");

        Console.WriteLine("PASS: selection edit commits include remote compressed removals and omit no-op undo entries.");
    }

    private static void ThrowsArgumentOutOfRange(Action action, string scenario)
    {
        try { action(); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException($"Selection commit rules accepted a negative {scenario}.");
    }
}
