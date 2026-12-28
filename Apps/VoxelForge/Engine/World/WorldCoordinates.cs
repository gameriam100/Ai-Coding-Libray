namespace VoxelForge.Engine.World;

public readonly record struct ChunkCoordinate(int X, int Y, int Z);

public readonly record struct VoxelChunkAddress(
    ChunkCoordinate Chunk,
    int LocalX,
    int LocalY,
    int LocalZ,
    int Index);

public static class WorldCoordinates
{
    public const int ChunkEdge = 16;
    public const int VoxelsPerChunk = ChunkEdge * ChunkEdge * ChunkEdge;

    public static VoxelChunkAddress GetChunkAddress(int x, int y, int z)
    {
        int chunkX = FloorDiv(x, ChunkEdge);
        int chunkY = FloorDiv(y, ChunkEdge);
        int chunkZ = FloorDiv(z, ChunkEdge);
        int localX = FloorMod(x, ChunkEdge);
        int localY = FloorMod(y, ChunkEdge);
        int localZ = FloorMod(z, ChunkEdge);
        int index = localX + ChunkEdge * (localZ + ChunkEdge * localY);

        return new VoxelChunkAddress(
            new ChunkCoordinate(chunkX, chunkY, chunkZ),
            localX,
            localY,
            localZ,
            index);
    }

    public static int FloorDiv(int value, int divisor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(divisor);
        int quotient = value / divisor;
        return value % divisor < 0 ? quotient - 1 : quotient;
    }

    public static int FloorMod(int value, int divisor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(divisor);
        int remainder = value % divisor;
        return remainder < 0 ? remainder + divisor : remainder;
    }
}
