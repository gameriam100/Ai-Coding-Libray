namespace VoxelForge.Native;

/// <summary>
/// Enforces the Raw Input packet ordering invariant: enqueue the packet's
/// motion before dispatching any button transition carried by that packet.
/// </summary>
internal static class OrderedPointerPacketRouter
{
    public static void Dispatch(
        bool hasMotion,
        double deltaX,
        double deltaY,
        Action<double, double>? enqueueMotion,
        Action dispatchButtons)
    {
        ArgumentNullException.ThrowIfNull(dispatchButtons);
        if (hasMotion)
            enqueueMotion?.Invoke(deltaX, deltaY);
        dispatchButtons();
    }
}
