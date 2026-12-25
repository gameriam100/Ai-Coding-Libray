namespace VoxelForge.Native;

internal static class VolumeGenerationPreflightDiagnostics
{
    public static void RunAll()
    {
        VerifySinglePageEstimate();
        VerifyPageBoundaryEstimate();
        VerifyOffsetOriginPageBoundaryEstimate();
        VerifyLargeThinVolumeEstimate();
        VerifySparseAndEmptyEstimates();
        VerifyCoordinateAndRequestValidation();
        VerifyCheckedVolumeOverflow();
        Console.WriteLine("PASS: volume-generation request validation and memory preflight estimates.");
    }

    private static void VerifySinglePageEstimate()
    {
        var request = new VolumeGenerationRequest(
            0, 0, 0, 16, 16, 16,
            VolumeGenerationPattern.Solid, materialId: 1);
        VolumeGenerationEstimate estimate = VolumeGenerationPreflight.Estimate(request);

        Require(estimate.LogicalPositionCount == 4_096, "A 16³ request must contain 4,096 positions.");
        Require(estimate.EstimatedOccupiedPositionCount == 4_096, "Solid requests must estimate every position as occupied.");
        Require(estimate.BoundingPageCount == 1 && estimate.MaximumAllocatedPageCount == 1,
            "A 16³ request must allocate at most one storage page.");
        Require(estimate.CurrentPageOccupancyCapacityBytes == 512,
            "A current microvoxel page must reserve 512 occupancy bytes.");
        Require(estimate.CurrentPageMaterialCapacityBytes == 8_192,
            "A current microvoxel page must reserve 8,192 material bytes.");
        Require(estimate.CurrentPagePayloadUpperBoundBytes == 8_704,
            "A current microvoxel page payload must total 8,704 bytes.");
        Require(estimate.MinimumPackedPayloadBytes == 8_704,
            "A dense packed 16³ lower-bound payload must total 8,704 bytes.");
    }

    private static void VerifyPageBoundaryEstimate()
    {
        var request = new VolumeGenerationRequest(
            -16, 0, 0, 17, 16, 16,
            VolumeGenerationPattern.Solid, materialId: 3);
        VolumeGenerationEstimate estimate = VolumeGenerationPreflight.Estimate(request);

        Require(estimate.BoundingPageCount == 2,
            "A width crossing the 16-cell page boundary must span two pages.");
        Require(estimate.MaximumAllocatedPageCount == 2,
            "A solid request crossing the page boundary must account for both pages.");
        Require(estimate.CurrentPagePayloadUpperBoundBytes == 17_408,
            "Two current page payloads must account for 17,408 bytes.");
    }


    private static void VerifyOffsetOriginPageBoundaryEstimate()
    {
        var request = new VolumeGenerationRequest(
            15, 0, 0, 2, 1, 1,
            VolumeGenerationPattern.Solid, materialId: 1);
        VolumeGenerationEstimate estimate = VolumeGenerationPreflight.Estimate(request);

        Require(estimate.BoundingPageCount == 2,
            "A two-cell volume starting at coordinate 15 must span both adjacent 16-cell pages.");
        Require(estimate.MaximumAllocatedPageCount == 2 &&
                estimate.CurrentPagePayloadUpperBoundBytes == 17_408,
            "The offset-origin page seam must reserve both current page payloads.");

        var negativeRequest = new VolumeGenerationRequest(
            -1, 0, 0, 2, 1, 1,
            VolumeGenerationPattern.Solid, materialId: 1);
        VolumeGenerationEstimate negativeEstimate = VolumeGenerationPreflight.Estimate(negativeRequest);
        Require(negativeEstimate.BoundingPageCount == 2,
            "A two-cell volume crossing from coordinate -1 to zero must span both signed pages.");
    }

    private static void VerifyLargeThinVolumeEstimate()
    {
        var request = new VolumeGenerationRequest(
            0, 0, 0, 4_000, 100_000, 1,
            VolumeGenerationPattern.Solid, materialId: 1);
        VolumeGenerationEstimate estimate = VolumeGenerationPreflight.Estimate(request);

        Require(estimate.LogicalPositionCount == 400_000_000,
            "The large stress request must retain its exact 400-million logical position count.");
        Require(estimate.BoundingPageCount == 1_562_500,
            "The thin volume must report the correct 16³ page count.");
        Require(estimate.MinimumPackedOccupancyBytes == 50_000_000,
            "The packed occupancy lower bound must be 50 MB.");
        Require(estimate.EstimatedPackedMaterialBytes == 800_000_000,
            "The packed material lower bound must be 800 MB.");
        Require(estimate.CurrentPagePayloadUpperBoundBytes == 13_600_000_000,
            "The current fixed 16³ page layout must expose the high memory cost of a one-cell-thick volume.");
    }

    private static void VerifySparseAndEmptyEstimates()
    {
        var sparse = new VolumeGenerationRequest(
            0, 0, 0, 16, 16, 16,
            VolumeGenerationPattern.ProceduralMask, materialId: 2,
            occupancyEstimateBasisPoints: 1);
        VolumeGenerationEstimate sparseEstimate = VolumeGenerationPreflight.Estimate(sparse);
        Require(sparseEstimate.EstimatedOccupiedPositionCount == 1,
            "Occupancy estimates must round upward so a sparse nonzero estimate is not lost.");
        Require(sparseEstimate.MaximumAllocatedPageCount == 1 &&
                sparseEstimate.CurrentPagePayloadUpperBoundBytes == 8_704,
            "One possible occupied cell can still force allocation of a complete current page.");

        var empty = new VolumeGenerationRequest(
            0, 0, 0, 4_000, 100_000, 1,
            VolumeGenerationPattern.ProceduralMask, materialId: 2,
            occupancyEstimateBasisPoints: 0);
        VolumeGenerationEstimate emptyEstimate = VolumeGenerationPreflight.Estimate(empty);
        Require(emptyEstimate.EstimatedOccupiedPositionCount == 0 &&
                emptyEstimate.MaximumAllocatedPageCount == 0 &&
                emptyEstimate.CurrentPagePayloadUpperBoundBytes == 0,
            "A zero-occupancy estimate must not reserve current storage pages.");
    }

    private static void VerifyCoordinateAndRequestValidation()
    {
        _ = new VolumeGenerationRequest(
            int.MinValue, int.MinValue, int.MinValue,
            4_294_967_296L, 4_294_967_296L, 4_294_967_296L,
            VolumeGenerationPattern.Solid, materialId: 1);

        Expect<ArgumentOutOfRangeException>(() => new VolumeGenerationRequest(
            0, 0, 0, 0, 1, 1,
            VolumeGenerationPattern.Solid, materialId: 1),
            "Zero width must be rejected.");
        Expect<ArgumentOutOfRangeException>(() => new VolumeGenerationRequest(
            int.MaxValue, 0, 0, 2, 1, 1,
            VolumeGenerationPattern.Solid, materialId: 1),
            "A volume extending beyond the signed coordinate range must be rejected.");
        Expect<ArgumentOutOfRangeException>(() => new VolumeGenerationRequest(
            0, 0, 0, 1, 1, 1,
            VolumeGenerationPattern.Solid, materialId: 0),
            "Material ID zero must be rejected.");
        Expect<ArgumentOutOfRangeException>(() => new VolumeGenerationRequest(
            0, 0, 0, 1, 1, 1,
            (VolumeGenerationPattern)255, materialId: 1),
            "Unknown generation patterns must be rejected.");
        Expect<ArgumentOutOfRangeException>(() => new VolumeGenerationRequest(
            0, 0, 0, 1, 1, 1,
            VolumeGenerationPattern.ProceduralMask, materialId: 1,
            occupancyEstimateBasisPoints: 10_001),
            "Occupancy estimates above 100% must be rejected.");
        Expect<ArgumentException>(() => new VolumeGenerationRequest(
            0, 0, 0, 1, 1, 1,
            VolumeGenerationPattern.Solid, materialId: 1,
            occupancyEstimateBasisPoints: 9_999),
            "A solid pattern must require a 100% occupancy estimate.");
    }

    private static void VerifyCheckedVolumeOverflow()
    {
        var request = new VolumeGenerationRequest(
            int.MinValue, int.MinValue, int.MinValue,
            4_294_967_296L, 4_294_967_296L, 4_294_967_296L,
            VolumeGenerationPattern.Solid, materialId: 1);
        Expect<OverflowException>(() => VolumeGenerationPreflight.Estimate(request),
            "A logical volume exceeding Int64 position capacity must fail before generation.");
    }

    private static void Expect<TException>(Action action, string message)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
