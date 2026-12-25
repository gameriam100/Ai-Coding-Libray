using System;

namespace VoxelForge.Native;

internal static class ChunkDistanceMathDiagnostics
{
    public static void RunAll()
    {
        VerifyExactSmallDistances();
        VerifyOppositeIntCoordinateExtremes();
        VerifyLongExtremeDeltas();
        VerifyFourChunkPriorityThreshold();
        VerifyChunkCenterPromotionBeforeMultiplication();
    }

    private static void VerifyExactSmallDistances()
    {
        Require(ChunkDistanceMath.GetSquaredDistance3D(3, 4, 0) == (UInt128)25,
            "A 3-4-5 distance must remain exact.");
        Require(ChunkDistanceMath.GetSquaredDistance3D(-3, -4, 0) == (UInt128)25,
            "Negative deltas must produce the same squared distance.");
        Require(ChunkDistanceMath.GetSquaredDistance3D(1, 2, 2) == (UInt128)9,
            "Three-dimensional distance components must all contribute.");
    }

    private static void VerifyOppositeIntCoordinateExtremes()
    {
        long delta = (long)int.MaxValue - int.MinValue;
        UInt128 expectedAxis = (UInt128)(ulong)delta * (ulong)delta;
        UInt128 axis = ChunkDistanceMath.GetSquaredDistance3D(delta, 0, 0);
        UInt128 diagonal = ChunkDistanceMath.GetSquaredDistance3D(delta, -delta, delta);

        Require(axis == expectedAxis && axis > (UInt128)long.MaxValue,
            "The full signed int-coordinate span must square exactly above Int64.MaxValue.");
        Require(diagonal == expectedAxis * 3,
            "The three-axis signed int-coordinate distance must not wrap when summed.");
        Require(ChunkDistanceMath.GetSquaredDistance3D(-delta, delta, -delta) == diagonal,
            "Distance ordering must be symmetric across signed coordinates.");
    }

    private static void VerifyLongExtremeDeltas()
    {
        UInt128 longMinimumSquare = (UInt128)1 << 126;
        Require(ChunkDistanceMath.GetSquaredDistance3D(long.MinValue, 0, 0) == longMinimumSquare,
            "The magnitude of long.MinValue must be squared without signed negation overflow.");
        Require(ChunkDistanceMath.GetSquaredDistance3D(long.MinValue, long.MinValue, long.MinValue) ==
            longMinimumSquare * 3,
            "Three long.MinValue deltas must fit in the exact UInt128 squared-distance sum.");
        Require(ChunkDistanceMath.GetSquaredDistance3D(long.MaxValue, 0, 0) <
            ChunkDistanceMath.GetSquaredDistance3D(long.MinValue, 0, 0),
            "The minimum signed 64-bit value has a magnitude one larger than the maximum positive value.");
    }

    private static void VerifyFourChunkPriorityThreshold()
    {
        Require(ChunkDistanceMath.GetSquaredDistance3D(4, 0, 0) >= (UInt128)16,
            "Four chunks of travel must reach the priority re-sort threshold.");
        Require(ChunkDistanceMath.GetSquaredDistance3D(3, 0, 0) < (UInt128)16,
            "Three chunks of travel must remain below the priority re-sort threshold.");
        Require(ChunkDistanceMath.GetSquaredDistance3D(2, 2, 2) < (UInt128)16,
            "The threshold must be based on 3D Euclidean distance, not only one axis.");
    }

    private static void VerifyChunkCenterPromotionBeforeMultiplication()
    {
        double expectedDelta = ((double)int.MaxValue - int.MinValue) * 16.0;
        double expectedSquared = expectedDelta * expectedDelta;
        double actual = ChunkDistanceMath.GetChunkCenterDistanceSquared(
            int.MaxValue, 0, 0,
            (double)int.MinValue * 16.0 + 8.0, 8.0, 8.0,
            16);

        Require(double.IsFinite(actual) && actual > 0,
            "Chunk-center priority distance at opposite int extremes must remain finite and positive.");
        Require(Math.Abs(actual - expectedSquared) <= expectedSquared * 1e-12,
            "Chunk-center coordinates must be promoted before chunk-size multiplication.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
