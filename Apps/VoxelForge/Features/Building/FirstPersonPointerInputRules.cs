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
    public static bool ShouldCaptureNativePointer(bool captureEnabled, int pressedButtonMask) =>
        captureEnabled && (pressedButtonMask & 0b111) != 0;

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
