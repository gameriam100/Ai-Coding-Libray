namespace VoxelForge.Native;

internal static class PerformancePhaseCollectorDiagnostics
{
    public static void RunAll()
    {
        var collector = new PerformancePhaseCollector();
        collector.SetEnabled(true);
        collector.RecordRenderSnapshotPreparation(2.5);
        PerformancePhaseSnapshot snapshot = collector.TakeWindowSnapshot();
        if (snapshot.RenderSnapshotPreparationSamples != 1 ||
            Math.Abs(snapshot.RenderSnapshotPreparationAverageMs - 2.5) > 0.01 ||
            Math.Abs(snapshot.RenderSnapshotPreparationMaximumMs - 2.5) > 0.01)
            throw new InvalidOperationException("Chunk snapshot preparation timing was not recorded correctly.");

        collector.SetEnabled(false);
        collector.RecordRenderSnapshotPreparation(9.0);
        snapshot = collector.TakeWindowSnapshot();
        if (snapshot.RenderSnapshotPreparationSamples != 0)
            throw new InvalidOperationException("Disabled performance collection still recorded snapshot timing.");
    }
}
