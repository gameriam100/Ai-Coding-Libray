namespace VoxelForge.Native;

internal static class ChunkVisibilityCandidateDiagnostics
{
    private const double ChunkSize = 16.0;
    private const double ChunkBoundingRadius = 13.85640646;
    private static readonly double[] CameraOffsets = [0.0, 8.0, 15.999];

    public static void RunAll()
    {
        for (int renderRadius = 2; renderRadius <= 31; renderRadius++)
        {
            int candidateRadius = ChunkVisibilityCandidateFilter.GetCandidateRadius(renderRadius);
            double maxVisibleDistance = renderRadius * ChunkSize + ChunkBoundingRadius;
            double maxVisibleDistanceSquared = maxVisibleDistance * maxVisibleDistance;

            foreach (double cameraX in CameraOffsets)
            foreach (double cameraY in CameraOffsets)
            foreach (double cameraZ in CameraOffsets)
            for (int dx = -renderRadius - 3; dx <= renderRadius + 3; dx++)
            for (int dy = -renderRadius - 3; dy <= renderRadius + 3; dy++)
            for (int dz = -renderRadius - 3; dz <= renderRadius + 3; dz++)
            {
                double x = dx * ChunkSize + ChunkSize * 0.5 - cameraX;
                double y = dy * ChunkSize + ChunkSize * 0.5 - cameraY;
                double z = dz * ChunkSize + ChunkSize * 0.5 - cameraZ;
                bool canBeVisible = x * x + y * y + z * z <= maxVisibleDistanceSquared;
                bool isCandidate = ChunkVisibilityCandidateFilter.ContainsOffset(dx, dy, dz, candidateRadius);
                if (canBeVisible && !isCandidate)
                    throw new InvalidOperationException(
                        $"Candidate filter omitted a potentially visible chunk at radius {renderRadius}, offset {dx},{dy},{dz}.");
            }
        }
    }
}
