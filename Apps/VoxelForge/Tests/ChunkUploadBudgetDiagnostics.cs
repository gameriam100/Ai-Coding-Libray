namespace VoxelForge.Native;

[RegressionSuite]
internal static class ChunkUploadBudgetDiagnostics
{
    private readonly record struct Candidate(int Id, int Priority, long Bytes);

    public static void RunAll()
    {
        FitsWithinByteAndCountBudgets();
        SkipsOversizedItemsWithoutBlockingSmallerOnes();
        AllowsOneOversizedUploadOnlyWhenNothingFits();
        PreservesNearFirstOrdering();
        HandlesEmptyAndZeroSizedCandidates();
        RejectsNegativeCandidateCosts();
        RandomizedSelectionsRespectProgressAndBudgets();
    }

    private static Candidate[] Select(Candidate[] candidates, int count, long budget, out int selectedCount)
    {
        var destination = new Candidate[count];
        selectedCount = ChunkUploadBudgetPolicy.Select(
            candidates, destination, count, budget,
            static candidate => candidate.Bytes,
            static candidate => candidate);
        return destination;
    }

    private static void FitsWithinByteAndCountBudgets()
    {
        Candidate[] candidates = [new(1, 0, 4), new(2, 1, 5), new(3, 2, 3)];
        Candidate[] selected = Select(candidates, 2, 9, out int count);
        Check(count == 2 && selected[0].Id == 1 && selected[1].Id == 2,
            "The selector must preserve priority order and obey the upload-count limit.");
        Check(selected.Take(count).Sum(item => item.Bytes) == 9,
            "A batch at the exact byte budget must be accepted.");
    }

    private static void SkipsOversizedItemsWithoutBlockingSmallerOnes()
    {
        Candidate[] candidates = [new(1, 0, 100), new(2, 1, 4), new(3, 2, 5), new(4, 3, 1)];
        Candidate[] selected = Select(candidates, 3, 5, out int count);
        Check(count == 2 && selected[0].Id == 2 && selected[1].Id == 4,
            "An oversized near chunk must not block later smaller chunks that fit the same frame.");
    }

    private static void AllowsOneOversizedUploadOnlyWhenNothingFits()
    {
        Candidate[] candidates = [new(1, 0, 100), new(2, 1, 80), new(3, 2, 70)];
        Candidate[] selected = Select(candidates, 4, 10, out int count);
        Check(count == 1 && selected[0].Id == 1,
            "When no candidate fits, exactly the highest-priority oversized upload must progress.");

        candidates = [new(1, 0, 100), new(2, 1, 2)];
        selected = Select(candidates, 4, 2, out count);
        Check(count == 1 && selected[0].Id == 2,
            "An oversized candidate must not be forced when any later candidate fits.");
    }

    private static void PreservesNearFirstOrdering()
    {
        Candidate[] candidates =
        [
            new(4, 4, 1), new(2, 2, 1), new(1, 1, 1), new(3, 3, 1)
        ];
        Array.Sort(candidates, static (a, b) => a.Priority.CompareTo(b.Priority));
        Candidate[] selected = Select(candidates, 4, 4, out int count);
        Check(count == 4 && selected.Select(item => item.Id).SequenceEqual([1, 2, 3, 4]),
            "The upload selector must preserve the caller's near-first priority order.");
    }

    private static void HandlesEmptyAndZeroSizedCandidates()
    {
        Candidate[] empty = [];
        Candidate[] selected = Select(empty, 0, 0, out int count);
        Check(count == 0, "An empty input cannot produce uploads.");

        Candidate[] candidates = [new(1, 0, 0), new(2, 1, 0), new(3, 2, 1)];
        selected = Select(candidates, 2, 0, out count);
        Check(count == 2 && selected[0].Id == 1 && selected[1].Id == 2,
            "Zero-cost candidates must be selectable even with a zero byte budget.");

        selected = Select(candidates, 8, -1, out count);
        Check(count == 1 && selected[0].Id == 3,
            "A negative budget is treated as zero and only the first positive-cost item may use the progress fallback.");
    }

    private static void RejectsNegativeCandidateCosts()
    {
        bool rejected = false;
        try
        {
            Select([new Candidate(1, 0, -1)], 1, 10, out _);
        }
        catch (ArgumentOutOfRangeException) { rejected = true; }
        Check(rejected, "Negative upload byte costs must be rejected instead of corrupting budget arithmetic.");
    }

    private static void RandomizedSelectionsRespectProgressAndBudgets()
    {
        var random = new Random(0x51A7);
        for (int iteration = 0; iteration < 2000; iteration++)
        {
            int total = random.Next(0, 80);
            var candidates = new Candidate[total];
            for (int i = 0; i < total; i++)
                candidates[i] = new Candidate(i, i, random.Next(0, 1_000_000));
            int maxCount = random.Next(0, 24);
            long budget = random.NextInt64(0, 2_000_000);
            Candidate[] selected = Select(candidates, maxCount, budget, out int count);
            int expectedLimit = Math.Min(selected.Length, Math.Max(1, maxCount));
            if (selected.Length == 0 || candidates.Length == 0) expectedLimit = 0;
            Check(count <= expectedLimit, $"Iteration {iteration}: upload count exceeded its hard limit.");
            Check(selected.Take(count).Select(item => item.Id).Distinct().Count() == count,
                $"Iteration {iteration}: a candidate was selected more than once.");
            Check(selected.Take(count).Select(item => item.Priority).SequenceEqual(
                selected.Take(count).Select(item => item.Priority).Order()),
                $"Iteration {iteration}: selected chunks lost priority order.");
            long totalBytes = selected.Take(count).Sum(item => item.Bytes);
            if (count > 0 && totalBytes > budget)
            {
                Check(count == 1 && candidates.Length > 0 && selected[0].Id == candidates[0].Id,
                    $"Iteration {iteration}: over-budget progress fallback was not a single highest-priority item.");
                Check(!candidates.Any(item => item.Bytes <= budget),
                    $"Iteration {iteration}: oversized fallback displaced an upload that fit.");
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
