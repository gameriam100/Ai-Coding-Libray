namespace VoxelForge.Native;

internal static class PointerCaptureRules
{
    public static bool ShouldReacquireAfterButtonRelease(bool cursorLocked) => cursorLocked;
}
