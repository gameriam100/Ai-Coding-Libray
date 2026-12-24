namespace VoxelForge.Native;

internal static class WorldPersistenceDiagnostics
{
    internal static void RunAll()
    {
        DateTime earlier = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime later = earlier.AddSeconds(1);

        Assert(
            WorldPersistenceSourceSelector.Select(true, later, true, earlier),
            WorldPersistenceSource.BinarySnapshot,
            "newer binary snapshot");
        Assert(
            WorldPersistenceSourceSelector.Select(true, earlier, true, later),
            WorldPersistenceSource.Autosave,
            "newer autosave manifest");
        Assert(
            WorldPersistenceSourceSelector.Select(true, earlier, true, earlier),
            WorldPersistenceSource.Autosave,
            "equal timestamps");
        Assert(
            WorldPersistenceSourceSelector.Select(true, later, false, DateTime.MinValue),
            WorldPersistenceSource.BinarySnapshot,
            "binary snapshot without autosave");
        Assert(
            WorldPersistenceSourceSelector.Select(false, DateTime.MinValue, true, later),
            WorldPersistenceSource.Autosave,
            "autosave without binary snapshot");
        Assert(
            WorldPersistenceSourceSelector.Select(false, DateTime.MinValue, false, DateTime.MinValue),
            WorldPersistenceSource.None,
            "no available save source");

        VerifyAutosaveBatchGate();
        Console.WriteLine("PASS: world restore chooses the newest available save source and handles missing sources.");
        Console.WriteLine("PASS: nested bulk-edit save batches coalesce to one commit request.");
    }

    private static void VerifyAutosaveBatchGate()
    {
        var gate = new AutosaveBatchGate();
        AssertCondition(gate.RequestSave(), "a normal world action requests an immediate save");

        gate.Begin();
        AssertCondition(!gate.RequestSave(), "the first save request is deferred during a bulk operation");
        AssertCondition(!gate.RequestSave(), "repeated cell edits do not trigger separate saves");

        gate.Begin();
        AssertCondition(!gate.RequestSave(), "nested edits remain deferred");
        AssertCondition(!gate.End(), "ending an inner batch does not commit");
        AssertCondition(gate.IsBatchActive, "the outer batch remains active");

        AssertCondition(gate.End(), "ending the outer batch releases one coalesced save request");
        AssertCondition(!gate.IsBatchActive, "the batch gate returns to idle");
        AssertCondition(gate.RequestSave(), "the next ordinary action can save immediately");

        gate.Begin();
        AssertCondition(!gate.End(), "an unchanged batch does not request a commit");
    }

    private static void AssertCondition(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException($"Autosave batch gate failed: {scenario}.");
    }

    private static void Assert(
        WorldPersistenceSource actual,
        WorldPersistenceSource expected,
        string scenario)
    {
        if (actual != expected)
            throw new InvalidOperationException(
                $"World persistence source selection failed for {scenario}: expected {expected}, got {actual}.");
    }
}
