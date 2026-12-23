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

        return Resolve(isInteractive, menuOpen, rawInputRegistered, nativeRendererStarted) == source;
    }
}
