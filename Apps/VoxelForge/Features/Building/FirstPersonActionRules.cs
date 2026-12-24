namespace VoxelForge.Native;

internal static class FirstPersonActionRules
{
    // First-person placement uses the same drag stroke as editor mode. A held
    // button extends one preview; it must never spawn periodic independent edits.
    public static bool UsesHoldRepeat(
        bool isInteractive, bool menuOpen, bool smallBlocksMode,
        string brushMode, bool selectionMode) => false;
}
