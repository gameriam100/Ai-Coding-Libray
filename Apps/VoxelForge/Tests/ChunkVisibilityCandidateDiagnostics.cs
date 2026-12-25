namespace VoxelForge.Native;

internal static class ChunkVisibilityCandidateDiagnostics
{
    private const double ChunkSize = 16.0;
    private const double ChunkBoundingRadius = 13.85640646;
    private static readonly double[] CameraOffsets = [0.0, 8.0, 15.999];

    public static void RunAll()
    {
        VerifySignedAndExtremeOffsets();
        for (int renderRadius = 2; renderRadius <= 31; renderRadius++)
        {
            int candidateRadius = ChunkVisibilityCandidateFilter.GetCandidateRadius(renderRadius);
            double maxVisibleDistance = renderRadius * ChunkSize + ChunkBoundingRadius;
            double maxVisibleDistanceSquared = maxVisibleDistance * maxVisibleDistance;
            int span = (renderRadius + 3) * 2 + 1;

            for (int sample = 0; sample < 8192; sample++)
            {
                int dx = (sample * 37 + renderRadius * 11) % span - renderRadius - 3;
                int dy = (sample * 53 + renderRadius * 7) % span - renderRadius - 3;
                int dz = (sample * 97 + renderRadius * 5) % span - renderRadius - 3;
                int offsetIndex = sample % 27;
                double cameraX = CameraOffsets[offsetIndex % 3];
                double cameraY = CameraOffsets[offsetIndex / 3 % 3];
                double cameraZ = CameraOffsets[offsetIndex / 9];

                double x = dx * ChunkSize + ChunkSize * 0.5 - cameraX;
                double y = dy * ChunkSize + ChunkSize * 0.5 - cameraY;
                double z = dz * ChunkSize + ChunkSize * 0.5 - cameraZ;
                bool canBeVisible = x * x + y * y + z * z <= maxVisibleDistanceSquared;
                bool isCandidate = ChunkVisibilityCandidateFilter.ContainsOffset(dx, dy, dz, candidateRadius);
                if (canBeVisible && !isCandidate)
                    throw new InvalidOperationException(
                        $"Candidate filter omitted a potentially visible chunk at radius {renderRadius}, offset {dx},{dy},{dz}.");
            }

            foreach (double cameraOffset in CameraOffsets)
            for (int dx = -renderRadius - 3; dx <= renderRadius + 3; dx++)
            {
                double x = dx * ChunkSize + ChunkSize * 0.5 - cameraOffset;
                bool canBeVisible = x * x <= maxVisibleDistanceSquared;
                bool isCandidate = ChunkVisibilityCandidateFilter.ContainsOffset(dx, 0, 0, candidateRadius);
                if (canBeVisible && !isCandidate)
                    throw new InvalidOperationException(
                        $"Candidate filter omitted an axial chunk at radius {renderRadius}, offset {dx}.");
            }
        }
    }

    private static void VerifySignedAndExtremeOffsets()
    {
        const int radius = 33;
        long intCoordinateDifference = (long)int.MaxValue - int.MinValue;

        if (ChunkVisibilityCandidateFilter.ContainsOffset(intCoordinateDifference, 0, 0, radius) ||
            ChunkVisibilityCandidateFilter.ContainsOffset(-intCoordinateDifference, 0, 0, radius))
            throw new InvalidOperationException(
                "Offsets between opposite signed chunk-coordinate extremes must not overflow into visible candidates.");

        if (ChunkVisibilityCandidateFilter.ContainsOffset(long.MinValue, 0, 0, radius) ||
            ChunkVisibilityCandidateFilter.ContainsOffset(long.MaxValue, 0, 0, radius))
            throw new InvalidOperationException(
                "Extreme 64-bit offsets must be rejected before squaring.");

        if (!ChunkVisibilityCandidateFilter.ContainsOffset(3, 4, 0, 5) ||
            ChunkVisibilityCandidateFilter.ContainsOffset(3, 4, 1, 5))
            throw new InvalidOperationException(
                "The bounded squared-distance test must preserve inclusive sphere boundaries.");

        if (!ChunkVisibilityCandidateFilter.ContainsOffset(0, 0, 0, -1) ||
            ChunkVisibilityCandidateFilter.ContainsOffset(1, 0, 0, -1))
            throw new InvalidOperationException(
                "A negative candidate radius must behave as a zero-radius origin-only filter.");
    }
}
