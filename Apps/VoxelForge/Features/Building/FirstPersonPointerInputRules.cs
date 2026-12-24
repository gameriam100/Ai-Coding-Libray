namespace VoxelForge.Native;

internal enum PointerButtonInputSource
{
    None,
    RawInput,
    NativeRenderer,
    Wpf,
    PhysicalRecovery
}

internal static class FirstPersonPointerInputRules
{
    // Native HWND capture follows the persistent first-person pointer lock,
    // not an individual button hold. Button-up ends the build stroke without
    // handing mouse routing back to the WPF viewport.
    public static bool ShouldCaptureNativePointer(bool captureEnabled) => captureEnabled;

    public static PointerButtonInputSource Resolve(
        bool isInteractive, bool menuOpen, bool rawInputRegistered, bool nativeRendererStarted)
    {
        if (!isInteractive || menuOpen)
            return PointerButtonInputSource.None;

        if (rawInputRegistered)
            return PointerButtonInputSource.RawInput;

        return nativeRendererStarted
            ? PointerButtonInputSource.NativeRenderer
            : PointerButtonInputSource.Wpf;
    }

    public static bool IsSourceActive(
        bool isInteractive, bool menuOpen, bool rawInputRegistered,
        bool nativeRendererStarted, PointerButtonInputSource source)
    {
        if (source == PointerButtonInputSource.PhysicalRecovery)
            return isInteractive && !menuOpen;

        if (!isInteractive || menuOpen)
            return source != PointerButtonInputSource.None;

        return source switch
        {
            PointerButtonInputSource.RawInput => rawInputRegistered,
            // The native window is a release-safe backup even when Raw Input
            // registered; transition mirrors suppress copies of the same click.
            PointerButtonInputSource.NativeRenderer => nativeRendererStarted,
            PointerButtonInputSource.Wpf => !nativeRendererStarted,
            _ => false
        };
    }
}
