namespace VoxelForge.Native;

internal static class BuildInteractionRules
{
    public static bool ShouldUseConnectedBlockAction(
        bool connectedBlocksEnabled, bool smallBlocksMode, bool isFloor, bool hasVoxel)
    {
        return connectedBlocksEnabled && !smallBlocksMode && !isFloor && hasVoxel;
    }
}
