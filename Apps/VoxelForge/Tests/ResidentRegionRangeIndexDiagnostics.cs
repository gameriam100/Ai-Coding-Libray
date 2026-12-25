namespace VoxelForge.Native;

internal static class ResidentRegionRangeIndexDiagnostics
{
    private readonly record struct TestRange(int Region, int FirstChunkIndex, int ChunkCount);
    private readonly record struct TestChunk(int Region, int Id);

    private static readonly Comparison<int> CompareRegions = static (left, right) => left.CompareTo(right);

    public static void RunAll()
    {
        VerifyInsertAndRemoveBoundaries();
        VerifyUnknownRemovalIsNoOp();
        VerifyMixedTraversalAgainstRebuild();
    }

    private static void VerifyInsertAndRemoveBoundaries()
    {
        var residents = new List<TestChunk>();
        var ranges = new List<TestRange>();

        Insert(residents, ranges, new TestChunk(2, 30));
        Insert(residents, ranges, new TestChunk(4, 40));
        Insert(residents, ranges, new TestChunk(6, 60));
        Insert(residents, ranges, new TestChunk(4, 41)); // middle of an existing range
        Insert(residents, ranges, new TestChunk(4, 39)); // front of an existing range
        Insert(residents, ranges, new TestChunk(4, 42)); // end of an existing range
        Insert(residents, ranges, new TestChunk(1, 10)); // before all regions
        Insert(residents, ranges, new TestChunk(5, 50)); // between existing regions
        Insert(residents, ranges, new TestChunk(8, 80)); // after all regions
        AssertMatchesRebuild(residents, ranges, "insert at front, middle, and end");

        RemoveAt(residents, ranges, FindChunk(residents, 4, 39)); // first chunk in a region
        AssertMatchesRebuild(residents, ranges, "remove first chunk from a multi-chunk region");
        RemoveAt(residents, ranges, FindChunk(residents, 4, 41)); // middle chunk in a region
        AssertMatchesRebuild(residents, ranges, "remove middle chunk from a region");
        RemoveAt(residents, ranges, FindChunk(residents, 4, 42)); // final key in a region
        AssertMatchesRebuild(residents, ranges, "remove final key while a region remains");
        RemoveAt(residents, ranges, FindChunk(residents, 4, 40)); // remove the region's last chunk
        AssertMatchesRebuild(residents, ranges, "delete region and shift the next region into its slot");
        RemoveAt(residents, ranges, FindChunk(residents, 1, 10)); // remove single-chunk first region
        AssertMatchesRebuild(residents, ranges, "delete first singleton region");
        RemoveAt(residents, ranges, FindChunk(residents, 5, 50)); // remove single-chunk middle region
        AssertMatchesRebuild(residents, ranges, "delete middle singleton region");
        RemoveAt(residents, ranges, FindChunk(residents, 8, 80)); // remove final region
        AssertMatchesRebuild(residents, ranges, "remove final singleton region");
    }

    private static void VerifyUnknownRemovalIsNoOp()
    {
        var ranges = new List<TestRange> { new(1, 0, 2), new(3, 2, 1) };
        bool removed = ResidentRegionRangeIndex.RemoveChunk(
            ranges, 2, CompareRegions,
            static range => range.Region,
            static range => range.FirstChunkIndex,
            static range => range.ChunkCount,
            static (range, first, count) => range with { FirstChunkIndex = first, ChunkCount = count });
        if (removed || !ranges.SequenceEqual(new[] { new TestRange(1, 0, 2), new TestRange(3, 2, 1) }))
            throw new InvalidOperationException("Removing an unknown region must leave the index unchanged.");
    }

    private static void VerifyMixedTraversalAgainstRebuild()
    {
        var random = new Random(0x5A17);
        var residents = new List<TestChunk>();
        var ranges = new List<TestRange>();
        int nextId = 0;

        for (int operation = 0; operation < 5_000; operation++)
        {
            bool insert = residents.Count == 0 || (residents.Count < 256 && random.Next(100) < 58);
            if (insert)
            {
                var chunk = new TestChunk(random.Next(-48, 49), nextId++);
                Insert(residents, ranges, chunk);
            }
            else
            {
                RemoveAt(residents, ranges, random.Next(residents.Count));
            }

            AssertMatchesRebuild(residents, ranges, $"deterministic mixed operation {operation}");
        }
    }

    private static void Insert(List<TestChunk> residents, List<TestRange> ranges, TestChunk chunk)
    {
        int index = residents.FindIndex(existing =>
            existing.Region > chunk.Region ||
            (existing.Region == chunk.Region && existing.Id > chunk.Id));
        if (index < 0) index = residents.Count;
        residents.Insert(index, chunk);

        ResidentRegionRangeIndex.InsertChunk(
            ranges, chunk.Region, index, new TestRange(chunk.Region, index, 1),
            CompareRegions,
            static range => range.Region,
            static range => range.FirstChunkIndex,
            static range => range.ChunkCount,
            static (range, first, count) => range with { FirstChunkIndex = first, ChunkCount = count });
    }

    private static void RemoveAt(List<TestChunk> residents, List<TestRange> ranges, int index)
    {
        TestChunk removed = residents[index];
        residents.RemoveAt(index);
        bool found = ResidentRegionRangeIndex.RemoveChunk(
            ranges, removed.Region, CompareRegions,
            static range => range.Region,
            static range => range.FirstChunkIndex,
            static range => range.ChunkCount,
            static (range, first, count) => range with { FirstChunkIndex = first, ChunkCount = count });
        if (!found)
            throw new InvalidOperationException($"Could not remove region {removed.Region} from the resident range index.");
    }

    private static int FindChunk(List<TestChunk> residents, int region, int id) =>
        residents.FindIndex(chunk => chunk.Region == region && chunk.Id == id);

    private static void AssertMatchesRebuild(
        IReadOnlyList<TestChunk> residents,
        IReadOnlyList<TestRange> actual,
        string scenario)
    {
        var expected = new List<TestRange>();
        for (int i = 0; i < residents.Count; i++)
        {
            int region = residents[i].Region;
            if (expected.Count > 0 && expected[^1].Region == region)
            {
                TestRange previous = expected[^1];
                expected[^1] = previous with { ChunkCount = previous.ChunkCount + 1 };
            }
            else
            {
                expected.Add(new TestRange(region, i, 1));
            }
        }

        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException(
                $"Incremental resident-region ranges diverged from a full rebuild after {scenario}.");

        foreach (TestRange range in actual)
        {
            if (range.FirstChunkIndex < 0 || range.ChunkCount <= 0 ||
                range.FirstChunkIndex > residents.Count - range.ChunkCount)
                throw new InvalidOperationException($"Invalid range bounds after {scenario}.");

            for (int i = range.FirstChunkIndex; i < range.FirstChunkIndex + range.ChunkCount; i++)
                if (residents[i].Region != range.Region)
                    throw new InvalidOperationException($"Range identity mismatch after {scenario}.");
        }
    }
}
