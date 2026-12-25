namespace VoxelForge.Native;

internal static class ResidentRegionRangeDiagnostics
{
    public static void RunAll()
    {
        VerifyValidRanges();
        VerifyInvalidBoundsAreRejected();
        VerifyCrossRegionAndStaleRangesAreRejected();
        VerifyNeighboringRangesSurviveTraversal();
    }

    private static void VerifyValidRanges()
    {
        int[] regions = { -2, -2, 0, 0, 0, 3, 3 };

        AssertValid(0, 2, regions, -2,
            "The first negative-coordinate region range");
        AssertValid(2, 3, regions, 0,
            "A middle region range");
        AssertValid(5, 2, regions, 3,
            "The final region range");
    }

    private static void VerifyInvalidBoundsAreRejected()
    {
        int[] regions = { 0, 0, 1, 1 };

        AssertInvalid(-1, 1, regions, 0, "A negative first index");
        AssertInvalid(4, 1, regions, 1, "A first index at the list length");
        AssertInvalid(0, 0, regions, 0, "An empty region range");
        AssertInvalid(0, -1, regions, 0, "A negative range length");
        AssertInvalid(2, int.MaxValue, regions, 1,
            "An oversized range without overflowing index arithmetic");
        AssertInvalid(0, 1, Array.Empty<int>(), 0,
            "A range against an empty resident list");
    }

    private static void VerifyCrossRegionAndStaleRangesAreRejected()
    {
        int[] residentsAfterRemoval = { -1, -1, 0, 0, 2, 2 };

        // This range was valid before a chunk was removed from region 0.
        // Its old count now reaches into the first chunk of region 2.
        AssertInvalid(2, 3, residentsAfterRemoval, 0,
            "A stale but in-bounds range that crosses into a neighboring region");
        AssertInvalid(2, 3, residentsAfterRemoval, 0,
            "A stale DDA ray-pass range after a chunk removal from the resident list");

        AssertInvalid(1, 3, residentsAfterRemoval, 0,
            "A range that starts in the preceding region");
        AssertInvalid(3, 2, residentsAfterRemoval, 0,
            "A range whose final entry belongs to a different region");
    }

    private static void VerifyNeighboringRangesSurviveTraversal()
    {
        var regions = new List<int> { -1, -1, 0, 0, 0, 1, 1 };
        AssertValid(0, 2, regions, -1, "Initial previous region");
        AssertValid(2, 3, regions, 0, "Initial active region");
        AssertValid(5, 2, regions, 1, "Initial following region");

        // Remove one resident from the active region as if a chunk crossed
        // the streaming boundary. The old range is stale; adjacent ranges
        // remain independently valid after their indices are updated.
        regions.RemoveAt(4);
        AssertInvalid(2, 3, regions, 0, "The pre-removal active-region range");
        AssertValid(0, 2, regions, -1, "Previous region after removal");
        AssertValid(2, 2, regions, 0, "Rebuilt active-region range");
        AssertValid(4, 2, regions, 1, "Following region after removal");

        // Insert the returning chunk into the sorted active region.
        regions.Insert(4, 0);
        AssertValid(2, 3, regions, 0, "Active region after re-entry");
        AssertValid(5, 2, regions, 1, "Following region after re-entry");
    }

    private static void AssertValid<TRegion>(
        int first, int count, IReadOnlyList<TRegion> regions,
        TRegion expected, string scenario)
    {
        if (!ResidentRegionRangeRules.IsValid(first, count, regions, expected, static value => value))
            throw new InvalidOperationException($"Resident-region range validation rejected {scenario}.");
    }

    private static void AssertInvalid<TRegion>(
        int first, int count, IReadOnlyList<TRegion> regions,
        TRegion expected, string scenario)
    {
        if (ResidentRegionRangeRules.IsValid(first, count, regions, expected, static value => value))
            throw new InvalidOperationException($"Resident-region range validation accepted {scenario}.");
    }
}
