namespace VoxelForge.Native;

internal static class ChunkStreamingRetentionPolicyDiagnostics
{
    public static void RunAll()
    {
        Check(ChunkStreamingRetentionPolicy.EffectiveBuffer(true, 2) == 2,
            "Enabled streaming retention must preserve the configured chunk buffer.");
        Check(ChunkStreamingRetentionPolicy.EffectiveBuffer(false, 2) == 0,
            "Disabled streaming retention must use no extra chunk buffer.");
        Check(ChunkStreamingRetentionPolicy.ShouldLookAhead(true, true, true, true),
            "Look-ahead must run when retention is enabled and the view is uncapped and focus is moving.");
        Check(!ChunkStreamingRetentionPolicy.ShouldLookAhead(false, true, true, true),
            "Disabling retention must always disable predicted look-ahead.");
        Check(!ChunkStreamingRetentionPolicy.ShouldLookAhead(true, false, true, true),
            "GPU-capped streaming must not look ahead.");
        Check(!ChunkStreamingRetentionPolicy.ShouldLookAhead(true, true, false, true),
            "Memory pressure must suppress look-ahead.");
        Check(!ChunkStreamingRetentionPolicy.ShouldLookAhead(true, true, true, false),
            "A stationary focus must not request look-ahead.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
