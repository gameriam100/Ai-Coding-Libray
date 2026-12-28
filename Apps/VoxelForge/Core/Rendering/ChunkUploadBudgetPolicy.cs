namespace VoxelForge.Native;

internal static class ChunkUploadBudgetPolicy
{
    public static int Select<TInput, TOutput>(
        IReadOnlyList<TInput> orderedCandidates,
        TOutput[] destination,
        int uploadLimit,
        long byteBudget,
        Func<TInput, long> getByteCost,
        Func<TInput, TOutput> project)
    {
        ArgumentNullException.ThrowIfNull(orderedCandidates);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(getByteCost);
        ArgumentNullException.ThrowIfNull(project);
        if (destination.Length == 0 || orderedCandidates.Count == 0) return 0;

        int limit = Math.Clamp(uploadLimit, 1, destination.Length);
        long budget = Math.Max(0, byteBudget);
        long selectedBytes = 0;
        int selectedCount = 0;
        bool hasOversized = false;
        TOutput oversized = default!;

        for (int i = 0; i < orderedCandidates.Count && selectedCount < limit; i++)
        {
            TInput candidate = orderedCandidates[i];
            long cost = getByteCost(candidate);
            if (cost < 0) throw new ArgumentOutOfRangeException(nameof(getByteCost), "Upload byte cost cannot be negative.");

            if (cost > budget - selectedBytes)
            {
                if (!hasOversized)
                {
                    oversized = project(candidate);
                    hasOversized = true;
                }
                continue;
            }

            destination[selectedCount++] = project(candidate);
            selectedBytes += cost;
        }

        // A single upload is atomic. Allow one oversized chunk when otherwise no
        // candidate could progress; never let it displace smaller fitting uploads.
        if (selectedCount == 0 && hasOversized)
            destination[selectedCount++] = oversized;

        return selectedCount;
    }
}
