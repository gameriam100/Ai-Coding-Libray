namespace VoxelForge.Native;

internal static class FirstPersonActionRules
{
    public static bool UsesHoldRepeat(
        bool isInteractive, bool menuOpen, bool smallBlocksMode,
        string brushMode, bool selectionMode) =>
        isInteractive && !menuOpen && !smallBlocksMode &&
        brushMode != "Drawing" && !selectionMode;
}
