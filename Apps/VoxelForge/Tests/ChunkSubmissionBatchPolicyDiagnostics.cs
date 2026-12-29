namespace VoxelForge.Native;

internal static class ChunkSubmissionBatchPolicyDiagnostics
{
    public static void RunAll()
    {
        var ranges = new List<ChunkSubmissionRange>();
        ChunkSubmissionBatchPolicy.FillUnbatched(5, ranges);
        Check(ranges.Count == 5, "Unbatched submission must create one range per resident chunk.");
        for (int i = 0; i < ranges.Count; i++)
            Check(ranges[i] == new ChunkSubmissionRange(i, 1),
                "Unbatched submission ranges must preserve each chunk's individual index.");

        ChunkSubmissionBatchPolicy.FillUnbatched(0, ranges);
        Check(ranges.Count == 0, "An empty resident list must produce no submission ranges.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
