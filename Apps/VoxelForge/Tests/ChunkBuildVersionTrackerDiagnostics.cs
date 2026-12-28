namespace VoxelForge.Native;

internal static class ChunkBuildVersionTrackerDiagnostics
{
    public static void RunAll()
    {
        UnknownGenerationsAreNeverCurrent();
        SupersededResultsCannotPublishOutOfOrder();
        InterleavedChunksRemainIndependent();
        var tracker = new ChunkBuildVersionTracker<string>();
        long first = tracker.Advance("chunk-a");
        if (!tracker.IsCurrent("chunk-a", first))
            throw new InvalidOperationException("A newly admitted chunk build was not current.");

        long superseding = tracker.Advance("chunk-a");
        if (tracker.IsCurrent("chunk-a", first) || !tracker.IsCurrent("chunk-a", superseding))
            throw new InvalidOperationException("A superseded chunk build remained eligible for publication.");

        long afterRemoval = tracker.Advance("chunk-a");
        if (tracker.IsCurrent("chunk-a", superseding) || !tracker.IsCurrent("chunk-a", afterRemoval))
            throw new InvalidOperationException("A removed or invalidated chunk build remained eligible for publication.");

        long otherChunk = tracker.Advance("chunk-b");
        if (!tracker.IsCurrent("chunk-b", otherChunk) || !tracker.IsCurrent("chunk-a", afterRemoval))
            throw new InvalidOperationException("Advancing one chunk generation changed another chunk's publication state.");

        string[] keys = tracker.GetKeys();
        if (keys.Length != 2 || !keys.Contains("chunk-a") || !keys.Contains("chunk-b"))
            throw new InvalidOperationException("Chunk build tracker did not expose its tracked chunk keys.");
    }
}
