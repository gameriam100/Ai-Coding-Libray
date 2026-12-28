namespace VoxelForge.Native;

internal static class BlockAtlasReadinessDiagnostics
{
    public static void RunAll()
    {
        Check(!Ready(uploadInFlight: true), "Chunk builds must wait while an atlas upload is in flight.");
        Check(!Ready(uploadedRevision: 4), "Chunk builds must wait for the current atlas revision.");
        Check(!Ready(uploadedBlockCount: 12), "Chunk builds must wait for the complete block mapping.");
        Check(!Ready(uploadedMaxLayers: 1024), "Chunk builds must wait for the current GPU layer limit.");
        Check(Ready(), "Matching, uploaded atlas state must release chunk streaming.");
    }

    private static bool Ready(
        bool uploadInFlight = false,
        int uploadedRevision = 5,
        int uploadedBlockCount = 16,
        int uploadedMaxLayers = 2048) =>
        BlockAtlasReadiness.IsReady(
            uploadInFlight, uploadedRevision, currentRevision: 5,
            uploadedBlockCount, currentBlockCount: 16,
            uploadedMaxLayers, currentMaxLayers: 2048);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
