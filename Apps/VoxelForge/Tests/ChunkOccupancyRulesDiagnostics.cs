namespace VoxelForge.Native;

internal static class ChunkOccupancyRulesDiagnostics
{
    public static void RunAll()
    {
        VerifyInteriorSixFaceOcclusion();
        VerifyChunkHaloBoundaryOcclusion();
        VerifyMissingAndPartialNeighborsRemainVisible();
        VerifyOutOfHaloNeighborsAreEmpty();
    }

    private static void VerifyInteriorSixFaceOcclusion()
    {
        var occupancy = new byte[18 * 18 * 18];
        MarkSixNeighbors(occupancy, 8, 8, 8);

        if (!ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, 8, 8, 8))
            throw new InvalidOperationException(
                "A parent volume surrounded by six occupied neighbors must be considered fully occluded.");

        Clear(occupancy, 8, 8, 7);
        if (ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, 8, 8, 8))
            throw new InvalidOperationException(
                "A single missing face neighbor must keep the grouped ray volume visible.");
    }

    private static void VerifyChunkHaloBoundaryOcclusion()
    {
        var occupancy = new byte[18 * 18 * 18];

        // Parent at the minimum chunk corner: its negative-axis neighbors live
        // in halo coordinate -1, which maps to occupancy index zero.
        MarkSixNeighbors(occupancy, 0, 0, 0);
        if (!ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, 0, 0, 0) ||
            !ChunkOccupancyRules.IsOccupied(occupancy, -1, 0, 0) ||
            !ChunkOccupancyRules.IsOccupied(occupancy, 0, -1, 0) ||
            !ChunkOccupancyRules.IsOccupied(occupancy, 0, 0, -1))
            throw new InvalidOperationException(
                "Negative-side chunk halo neighbors were not included in parent-volume occlusion.");

        Array.Clear(occupancy);
        // Parent at the maximum chunk corner: its positive-axis neighbors live
        // in halo coordinate 16, which maps to occupancy index seventeen.
        MarkSixNeighbors(occupancy, 15, 15, 15);
        if (!ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, 15, 15, 15) ||
            !ChunkOccupancyRules.IsOccupied(occupancy, 16, 15, 15) ||
            !ChunkOccupancyRules.IsOccupied(occupancy, 15, 16, 15) ||
            !ChunkOccupancyRules.IsOccupied(occupancy, 15, 15, 16))
            throw new InvalidOperationException(
                "Positive-side chunk halo neighbors were not included in parent-volume occlusion.");
    }

    private static void VerifyMissingAndPartialNeighborsRemainVisible()
    {
        var occupancy = new byte[18 * 18 * 18];
        MarkSixNeighbors(occupancy, 0, 8, 8);

        // A partial custom shape neighbor is represented as zero in the
        // conservative occupancy snapshot and must not hide the ray volume.
        Clear(occupancy, -1, 8, 8);
        if (ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, 0, 8, 8))
            throw new InvalidOperationException(
                "A partial/missing custom-shape neighbor must not falsely occlude a grouped ray volume.");

        Set(occupancy, -1, 8, 8);
        if (!ChunkOccupancyRules.IsParentVolumeFullyOccluded(occupancy, 0, 8, 8))
            throw new InvalidOperationException(
                "Restoring the sixth occupied face must restore fully-occluded classification.");
    }

    private static void VerifyOutOfHaloNeighborsAreEmpty()
    {
        var occupancy = new byte[18 * 18 * 18];
        Array.Fill(occupancy, (byte)1);
        if (ChunkOccupancyRules.IsOccupied(occupancy, -2, 0, 0) ||
            ChunkOccupancyRules.IsOccupied(occupancy, 17, 0, 0) ||
            ChunkOccupancyRules.IsOccupied(occupancy, 0, 17, 0))
            throw new InvalidOperationException(
                "Occupancy reads beyond the one-cell halo must remain empty.");
    }

    private static void MarkSixNeighbors(byte[] occupancy, int x, int y, int z)
    {
        Set(occupancy, x + 1, y, z);
        Set(occupancy, x - 1, y, z);
        Set(occupancy, x, y + 1, z);
        Set(occupancy, x, y - 1, z);
        Set(occupancy, x, y, z + 1);
        Set(occupancy, x, y, z - 1);
    }

    private static void Set(byte[] occupancy, int x, int y, int z) =>
        occupancy[(x + 1) + 18 * ((y + 1) + 18 * (z + 1))] = 1;

    private static void Clear(byte[] occupancy, int x, int y, int z) =>
        occupancy[(x + 1) + 18 * ((y + 1) + 18 * (z + 1))] = 0;
}
