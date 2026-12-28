namespace VoxelForge.Native;

internal static class BlockAtlasReadiness
{
    public static bool IsReady(
        bool uploadInFlight,
        int uploadedRevision,
        int currentRevision,
        int uploadedBlockCount,
        int currentBlockCount,
        int uploadedMaxLayers,
        int currentMaxLayers) =>
        !uploadInFlight &&
        uploadedRevision == currentRevision &&
        uploadedBlockCount == currentBlockCount &&
        uploadedMaxLayers == currentMaxLayers;
}
