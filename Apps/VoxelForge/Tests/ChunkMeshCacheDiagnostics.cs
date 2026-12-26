namespace VoxelForge.Native;

[RegressionSuite]
internal static class ChunkMeshCacheDiagnostics
{
    private const long Mb = 1024L * 1024L, Gb = 1024L * Mb;

    public static void RunAll()
    {
        VerifyOrder();
        VerifyBudget();
        VerifyHeapTrim();
        Console.WriteLine("Chunk mesh cache diagnostics passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void VerifyOrder()
    {
        var cache = new ChunkMeshCache<int>();
        cache.Add(1, 100);
        cache.Add(2, 100);
        cache.Add(3, 100);
        cache.Add(1, 50); // leaves the view again: newest now
        Require(cache.Bytes == 250 && cache.Count == 3 && cache.Contains(1), "Adding twice counts once.");
        Require(!cache.TryTakeOldest(250, out _), "Within the budget nothing goes.");
        Require(cache.TryTakeOldest(200, out int first) && first == 2, "The one that left first goes first.");
        Require(!cache.TryTakeOldest(200, out _) && cache.Bytes == 150, "Only as much as needed goes.");
        Require(cache.Remove(3) && !cache.Remove(3) && !cache.Contains(3) && cache.Bytes == 50,
            "A chunk wanted again leaves the cache.");
        Require(cache.TryTakeOldest(0, out int last) && last == 1 && cache.Count == 0 && cache.Bytes == 0,
            "Budget zero empties the cache.");

        for (int i = 0; i <= ChunkMeshCache<int>.MaximumChunks; i++) cache.Add(i, 1);
        Require(cache.TryTakeOldest(long.MaxValue, out int oldest) && oldest == 0 &&
            !cache.TryTakeOldest(long.MaxValue, out _), "The count is limited too.");
    }

    private static void VerifyBudget()
    {
        Require(ChunkCacheBudget.Bytes(Gb, 448 * Mb, 200 * Mb, 100 * Mb, 0, false) == 112 * Mb,
            "A quarter of the smaller limit.");
        Require(ChunkCacheBudget.Bytes(Gb, 4 * Gb, 200 * Mb, Gb - 30 * Mb, 0, false) == 30 * Mb,
            "Only what the wanted chunks leave.");
        Require(ChunkCacheBudget.Bytes(Gb, 448 * Mb, 200 * Mb, 2 * Gb, 0, false) == 0, "Never below zero.");
        Require(ChunkCacheBudget.Bytes(Gb, 448 * Mb, 200 * Mb, 100 * Mb, 50 * Mb, true) == 0,
            "Nothing while the view is limited.");
        Require(ChunkCacheBudget.Bytes(Gb, 448 * Mb, 440 * Mb, 100 * Mb, 50 * Mb, false) == 50 * Mb,
            "A nearly full GPU does not let the cache grow.");
    }

    private static void VerifyHeapTrim()
    {
        Require(HeapTrim.IsWorthIt(420 * Mb, 190 * Mb), "Much slack is handed back.");
        Require(!HeapTrim.IsWorthIt(260 * Mb, 190 * Mb), "Little slack is not worth a pause.");
        Require(!HeapTrim.IsWorthIt(2 * Gb, Gb), "A big heap would pause too long.");
    }
}
