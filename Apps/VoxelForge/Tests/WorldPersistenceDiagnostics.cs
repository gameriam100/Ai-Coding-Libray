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
            WorldPersistenceSource.AutosaveManifest,
            "newer autosave manifest");
        Assert(
            WorldPersistenceSourceSelector.Select(true, earlier, true, earlier),
            WorldPersistenceSource.AutosaveManifest,
            "equal timestamps");
        Assert(
            WorldPersistenceSourceSelector.Select(true, later, false, DateTime.MinValue),
            WorldPersistenceSource.BinarySnapshot,
            "binary snapshot without autosave");
        Assert(
            WorldPersistenceSourceSelector.Select(false, DateTime.MinValue, true, later),
            WorldPersistenceSource.AutosaveManifest,
            "autosave without binary snapshot");
        Assert(
            WorldPersistenceSourceSelector.Select(false, DateTime.MinValue, false, DateTime.MinValue),
            WorldPersistenceSource.None,
            "no available save source");

        Console.WriteLine("PASS: world restore chooses the newest available save source and handles missing sources.");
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
