namespace VoxelForge.Native;

internal static class ChunkRegionMathDiagnostics
{
    public static void RunAll()
    {
        VerifySignedBoundaryValues();
        VerifyFloorDivisionInvariant();
        VerifyNeighboringRegionGrouping();
    }

    private static void VerifySignedBoundaryValues()
    {
        (int Value, int Expected)[] cases =
        [
            (int.MinValue, -1_073_741_824),
            (int.MinValue + 1, -1_073_741_824),
            (int.MinValue + 2, -1_073_741_823),
            (-7, -4),
            (-6, -3),
            (-5, -3),
            (-4, -2),
            (-3, -2),
            (-2, -1),
            (-1, -1),
            (0, 0),
            (1, 0),
            (2, 1),
            (3, 1),
            (4, 2),
            (5, 2),
            (int.MaxValue - 1, 1_073_741_823),
            (int.MaxValue, 1_073_741_823)
        ];

        foreach ((int value, int expected) in cases)
        {
            int actual = ChunkRegionMath.FloorDivTwo(value);
            if (actual != expected)
                throw new InvalidOperationException(
                    $"FloorDivTwo({value}) expected {expected}, got {actual}.");
        }
    }

    private static void VerifyFloorDivisionInvariant()
    {
        int[] boundaries =
        [
            int.MinValue, int.MinValue + 1, int.MinValue + 2,
            -1_000_003, -65_537, -65_536, -65_535,
            -33, -32, -31, -5, -4, -3, -2, -1,
            0, 1, 2, 3, 4, 5, 31, 32, 33,
            65_535, 65_536, 65_537, 1_000_003,
            int.MaxValue - 2, int.MaxValue - 1, int.MaxValue
        ];

        foreach (int value in boundaries)
            AssertFloorInvariant(value);

        // Probe deterministic values from both ends and around zero without
        // relying on random seeds or narrowing the arithmetic back to int.
        for (int i = 0; i < 100_000; i++)
        {
            int nearMinimum = (int)(int.MinValue + (long)i * 17 % 1_000_003);
            int nearMaximum = (int)(int.MaxValue - (long)i * 19 % 1_000_003);
            int aroundZero = i - 50_000;
            AssertFloorInvariant(nearMinimum);
            AssertFloorInvariant(nearMaximum);
            AssertFloorInvariant(aroundZero);
        }
    }

    private static void AssertFloorInvariant(int value)
    {
        int region = ChunkRegionMath.FloorDivTwo(value);
        long lowerInclusive = (long)region * 2L;
        long upperExclusive = lowerInclusive + 2L;
        if (value < lowerInclusive || value >= upperExclusive)
            throw new InvalidOperationException(
                $"FloorDivTwo({value}) mapped outside its two-coordinate region [{lowerInclusive}, {upperExclusive}).");
    }

    private static void VerifyNeighboringRegionGrouping()
    {
        // The lower-most pair must group together and remain negative. Its next
        // chunk belongs to the next region; the transition must not wrap positive.
        int firstRegion = ChunkRegionMath.FloorDivTwo(int.MinValue);
        if (ChunkRegionMath.FloorDivTwo(int.MinValue + 1) != firstRegion ||
            ChunkRegionMath.FloorDivTwo(int.MinValue + 2) != firstRegion + 1)
            throw new InvalidOperationException(
                "Resident region grouping wrapped or split the first signed coordinate pair.");

        if (ChunkRegionMath.FloorDivTwo(-2) != -1 ||
            ChunkRegionMath.FloorDivTwo(-1) != -1 ||
            ChunkRegionMath.FloorDivTwo(0) != 0)
            throw new InvalidOperationException(
                "Region grouping around zero must use floor division for negative coordinates.");
    }
}
