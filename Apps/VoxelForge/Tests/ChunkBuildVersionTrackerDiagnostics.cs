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

    private static void UnknownGenerationsAreNeverCurrent()
    {
        var tracker = new ChunkBuildVersionTracker<string>();
        if (tracker.IsCurrent("never-admitted", 0) || tracker.IsCurrent("never-admitted", -1))
            throw new InvalidOperationException("An unadmitted chunk generation was accepted as current.");
    }

    private static void SupersededResultsCannotPublishOutOfOrder()
    {
        var tracker = new ChunkBuildVersionTracker<string>();
        var random = new Random(0xC4A7);
        for (int chunk = 0; chunk < 256; chunk++)
        {
            string key = $"chunk-{chunk}";
            int generations = random.Next(2, 32);
            var versions = new long[generations];
            for (int generation = 0; generation < generations; generation++)
                versions[generation] = tracker.Advance(key);

            int[] completionOrder = Enumerable.Range(0, generations)
                .OrderBy(_ => random.Next()).ToArray();
            foreach (int completed in completionOrder)
            {
                bool shouldPublish = completed == generations - 1;
                if (tracker.IsCurrent(key, versions[completed]) != shouldPublish)
                    throw new InvalidOperationException(
                        $"Out-of-order completion was mishandled for {key}, generation {completed}.");
            }
        }
    }

    private static void InterleavedChunksRemainIndependent()
    {
        var tracker = new ChunkBuildVersionTracker<(int X, int Y, int Z)>();
        var random = new Random(0x517E);
        var latest = new Dictionary<(int X, int Y, int Z), long>();
        for (int i = 0; i < 4096; i++)
        {
            var key = (random.Next(-12, 13), random.Next(-4, 5), random.Next(-12, 13));
            long previous = latest.GetValueOrDefault(key);
            long next = tracker.Advance(key);
            if (next != previous + 1)
                throw new InvalidOperationException("A chunk generation did not advance monotonically.");
            latest[key] = next;
            if (random.Next(4) == 0 && tracker.IsCurrent(key, previous))
                throw new InvalidOperationException("A superseded generation remained current.");
        }

        foreach (var (key, version) in latest)
            if (!tracker.IsCurrent(key, version))
                throw new InvalidOperationException($"Interleaving other chunks invalidated current chunk {key}.");
    }


}
