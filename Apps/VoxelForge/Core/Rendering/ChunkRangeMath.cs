namespace VoxelForge.Native;

internal readonly record struct ChunkKeyBounds(
    int MinX, int MinY, int MinZ,
    int MaxX, int MaxY, int MaxZ);

/// <summary>
/// Converts an inclusive voxel selection into the render-chunk range that must
/// be invalidated. Only selection edges that lie on chunk boundaries add the
/// neighboring chunk halo required by cross-chunk face and corner lighting.
/// </summary>
internal static class ChunkRangeMath
{
    public static ChunkKeyBounds GetAffectedChunkBounds(
        Cell min, Cell max, int chunkSize, int chunkPadding = 0)
    {
        if (chunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
            throw new ArgumentException("Selection minimum must not exceed its maximum.");
        
        int minX = FloorDiv(min.X, chunkSize);
        int minY = FloorDiv(min.Y, chunkSize);
        int minZ = FloorDiv(min.Z, chunkSize);
        int maxX = FloorDiv(max.X, chunkSize);
        int maxY = FloorDiv(max.Y, chunkSize);
        int maxZ = FloorDiv(max.Z, chunkSize);

        if (FloorMod(min.X, chunkSize) == 0) minX--;
        if (FloorMod(min.Y, chunkSize) == 0) minY--;
        if (FloorMod(min.Z, chunkSize) == 0) minZ--;
        if (FloorMod(max.X, chunkSize) == chunkSize - 1) maxX++;
        if (FloorMod(max.Y, chunkSize) == chunkSize - 1) maxY++;
        if (FloorMod(max.Z, chunkSize) == chunkSize - 1) maxZ++;

        int padding = Math.Clamp(chunkPadding, 0, 2);
        return new ChunkKeyBounds(
            minX - padding, minY - padding, minZ - padding,
            maxX + padding, maxY + padding, maxZ + padding);
    }

    private static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        return remainder < 0 ? quotient - 1 : quotient;
    }

    private static int FloorMod(int value, int divisor)
    {
        int remainder = value % divisor;
        return remainder < 0 ? remainder + divisor : remainder;
    }
}
