namespace VoxelForge.Native;

internal static class ChunkVisibilityCandidateDiagnostics
{
    private const double ChunkSize = 16.0;
    private const double ChunkBoundingRadius = 13.85640646;
    private static readonly double[] CameraOffsets = [0.0, 8.0, 15.999];

    public static void RunAll()
    {
        VerifySignedAndExtremeOffsets();
        VerifyStreamingRangeBoundaries();
        VerifyCompressedRegionRangeClipping();
        VerifyCompressedRegionSeamOffsets();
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

    private static void VerifyStreamingRangeBoundaries()
    {
        long oppositeIntExtremes = (long)int.MaxValue - int.MinValue;

        if (ChunkVisibilityCandidateFilter.IsWithinRenderRange(
            oppositeIntExtremes, 0, 0, horizontalRadiusChunks: 64, verticalRadiusChunks: 8) ||
            ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                -oppositeIntExtremes, 0, 0, horizontalRadiusChunks: 64, verticalRadiusChunks: 8) ||
            ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                0, 0, oppositeIntExtremes, horizontalRadiusChunks: 64, verticalRadiusChunks: 8))
            throw new InvalidOperationException(
                "Streaming range checks must reject opposite signed chunk-coordinate extremes before squaring.");

        if (!ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                3, 7, 4, horizontalRadiusChunks: 5, verticalRadiusChunks: 7) ||
            !ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                -3, -7, -4, horizontalRadiusChunks: 5, verticalRadiusChunks: 7))
            throw new InvalidOperationException(
                "Streaming range checks must include horizontal and vertical boundary coordinates.");

        if (ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                3, 8, 4, horizontalRadiusChunks: 5, verticalRadiusChunks: 7) ||
            ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                4, 0, 4, horizontalRadiusChunks: 5, verticalRadiusChunks: 7))
            throw new InvalidOperationException(
                "Streaming range checks must reject coordinates outside the configured horizontal or vertical radius.");

        if (!ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                int.MinValue, 0, 0, horizontalRadiusChunks: int.MinValue, verticalRadiusChunks: 0))
            throw new InvalidOperationException(
                "The streaming range predicate must widen int.MinValue before applying the horizontal radius.");

        if (ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                0, 0, 0, horizontalRadiusChunks: 5, verticalRadiusChunks: -1))
            throw new InvalidOperationException(
                "A negative vertical radius must not admit any chunk.");
    }

    private static void VerifyCompressedRegionRangeClipping()
    {
        var worldBounds = new MicroVoxelRegionBounds(
            int.MinValue, int.MinValue, int.MinValue,
            int.MaxValue, int.MaxValue, int.MaxValue);
        if (!ChunkVisibilityCandidateFilter.TryGetClippedMicroChunkBounds(
            worldBounds, cameraChunkX: 10, cameraChunkY: 4, cameraChunkZ: -9,
            horizontalRadiusChunks: 5, verticalRadiusChunks: 2,
            out RenderChunkKeyBounds clipped) ||
            clipped != new RenderChunkKeyBounds(5, 2, -14, 15, 6, -4))
            throw new InvalidOperationException(
                "A world-sized compressed descriptor must clip to the bounded camera streaming window before candidate enumeration.");

        var signedBounds = new MicroVoxelRegionBounds(-257, 0, -1, -1, 255, 256);
        if (!ChunkVisibilityCandidateFilter.TryGetClippedMicroChunkBounds(
            signedBounds, cameraChunkX: -1, cameraChunkY: 0, cameraChunkZ: 0,
            horizontalRadiusChunks: 3, verticalRadiusChunks: 2,
            out RenderChunkKeyBounds signed) ||
            signed != new RenderChunkKeyBounds(-2, 0, -1, -1, 0, 1))
            throw new InvalidOperationException(
                "Compressed descriptor clipping must use floor division at negative microvoxel render-chunk boundaries.");

        var distantBounds = new MicroVoxelRegionBounds(10_000_000, 0, 0, 10_000_255, 255, 255);
        if (ChunkVisibilityCandidateFilter.TryGetClippedMicroChunkBounds(
            distantBounds, cameraChunkX: 0, cameraChunkY: 0, cameraChunkZ: 0,
            horizontalRadiusChunks: 2, verticalRadiusChunks: 2,
            out _))
            throw new InvalidOperationException(
                "A compressed descriptor outside the camera streaming window must not yield any chunk candidates.");

        if (ChunkVisibilityCandidateFilter.TryGetClippedMicroChunkBounds(
            worldBounds, 0, 0, 0, 8, -1, out _))
            throw new InvalidOperationException(
                "A negative vertical streaming radius must not produce compressed-region candidates.");
    }

    private static void VerifyCompressedRegionSeamOffsets()
    {
        var chunk = new MicroVoxelRegionBounds(0, 0, 0, 255, 255, 255);
        var partialMinX = new MicroVoxelRegionBounds(0, 64, 128, 32, 127, 191);
        var xSeams = ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [partialMinX], chunk);
        if (xSeams != new CompressedRegionSeamOffsets(-1, 0, 0, 0, 0, 0))
            throw new InvalidOperationException(
                "A partial overlap on the minimum-X face must refresh the adjacent chunk even when Y/Z do not reach their far edges.");

        var partialMaxX = new MicroVoxelRegionBounds(223, 64, 128, 255, 127, 191);
        var xMaxSeams = ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [partialMaxX], chunk);
        if (xMaxSeams != new CompressedRegionSeamOffsets(0, 1, 0, 0, 0, 0))
            throw new InvalidOperationException(
                "A partial overlap on the maximum-X face must refresh the adjacent chunk.");

        var partialMinY = new MicroVoxelRegionBounds(64, 0, 128, 127, 32, 191);
        var ySeams = ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [partialMinY], chunk);
        if (ySeams != new CompressedRegionSeamOffsets(0, 0, -1, 0, 0, 0))
            throw new InvalidOperationException(
                "A partial overlap on the minimum-Y face must refresh the adjacent chunk.");

        var partialMaxY = new MicroVoxelRegionBounds(64, 223, 128, 127, 255, 191);
        var yMaxSeams = ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [partialMaxY], chunk);
        if (yMaxSeams != new CompressedRegionSeamOffsets(0, 0, 0, 1, 0, 0))
            throw new InvalidOperationException(
                "A partial overlap on the maximum-Y face must refresh the adjacent chunk.");

        var partialMinZ = new MicroVoxelRegionBounds(128, 64, 0, 191, 127, 32);
        var zMinSeams = ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [partialMinZ], chunk);
        if (zMinSeams != new CompressedRegionSeamOffsets(0, 0, 0, 0, -1, 0))
            throw new InvalidOperationException(
                "A partial overlap on the minimum-Z face must refresh the adjacent chunk.");

        var partialMaxZ = new MicroVoxelRegionBounds(64, 128, 223, 127, 191, 255);
        var zMaxSeams = ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [partialMaxZ], chunk);
        if (zMaxSeams != new CompressedRegionSeamOffsets(0, 0, 0, 0, 0, 1))
            throw new InvalidOperationException(
                "A partial overlap on the maximum-Z face must refresh the adjacent chunk.");

        var noOverlap = new MicroVoxelRegionBounds(300, 300, 300, 350, 350, 350);
        if (ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [noOverlap], chunk) != default)
            throw new InvalidOperationException(
                "A compressed region outside the render chunk must not produce seam neighbors.");

        var corner = new MicroVoxelRegionBounds(0, 0, 0, 31, 31, 31);
        var cornerSeams = ChunkVisibilityCandidateFilter.GetCompressedRegionSeamOffsets(
            [corner], chunk);
        if (cornerSeams != new CompressedRegionSeamOffsets(-1, 0, -1, 0, -1, 0))
            throw new InvalidOperationException(
                "A compressed region touching three minimum faces must refresh all three face, edge, and corner neighbor directions.");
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
