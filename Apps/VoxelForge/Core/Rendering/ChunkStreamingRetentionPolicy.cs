namespace VoxelForge.Native;

internal static class ChunkStreamingRetentionPolicy
{
    public static int EffectiveBuffer(bool enabled, int configuredBuffer) =>
        enabled ? Math.Max(0, configuredBuffer) : 0;

    public static bool ShouldLookAhead(
        bool enabled, bool viewRadiusUncapped, bool memoryPressureNormal, bool focusMoved) =>
        enabled && viewRadiusUncapped && memoryPressureNormal && focusMoved;
}
