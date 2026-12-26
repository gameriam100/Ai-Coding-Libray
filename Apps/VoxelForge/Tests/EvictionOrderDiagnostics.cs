namespace VoxelForge.Native;

/// <summary>Eviction order while the mesh cache changes under it.</summary>
[RegressionSuite]
internal static class EvictionOrderDiagnostics
{
    public static void RunAll()
    {
        var chunks = new List<(int X, int Y, int Z)>();
        for (int x = -20; x <= 20; x++)
        for (int z = -20; z <= 20; z++) chunks.Add((x, 0, z));

        // The answer flips on every question, as when the UI thread caches and trims.
        var asked = new Dictionary<(int X, int Y, int Z), int>();
        bool Flipping((int X, int Y, int Z) chunk)
        {
            int count = asked[chunk] = asked.GetValueOrDefault(chunk) + 1;
            return (count + chunk.X + chunk.Z & 1) == 0;
        }
        var focus = new StreamingFocus(8, 8, 8, 8, 8, 8, 0, -1, Flipping);
        List<EvictionCandidate> order = EvictionOrder.FarthestFirst(chunks, (0, 0, 0), focus);

        Require(order.Count == chunks.Count && asked.Values.All(count => count == 1), "Each chunk is measured once.");
        for (int i = 1; i < order.Count; i++)
            Require(order[i - 1].Distance >= order[i].Distance, "Farthest first.");
        int cached = order.Count(candidate => candidate.Cached);
        Require(cached > 0 && order.Take(cached).All(candidate => candidate.Cached), "Cached chunks go first.");

        var still = new StreamingFocus(8, 8, 8, 8, 8, 8, 0, -1);
        Require(EvictionOrder.Measure((0, 0, 10), (0, 0, 0), still).Distance >
                EvictionOrder.Measure((0, 0, -10), (0, 0, 0), still).Distance, "Behind goes before in front.");
        Console.WriteLine("PASS: eviction measures each chunk once and drops cached, then farthest.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
