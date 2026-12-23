namespace VoxelForge.Native;

internal static class PointerLockRules
{
    public static bool ShouldKeepPointerClipped(
        bool isInteractive, bool menuOpen, bool isActive, bool viewportVisible,
        double viewportWidthDip, double viewportHeightDip) =>
        isInteractive && !menuOpen && isActive && viewportVisible &&
        double.IsFinite(viewportWidthDip) && double.IsFinite(viewportHeightDip) &&
        viewportWidthDip > 1 && viewportHeightDip > 1;
}
