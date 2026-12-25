using System;

namespace VoxelForge.Native;

/// <summary>
/// Overflow-safe distance calculations for signed chunk-coordinate scheduling.
/// </summary>
internal static class ChunkDistanceMath
{
    public static UInt128 GetSquaredDistance3D(long dx, long dy, long dz)
    {
        UInt128 x = Square(GetMagnitude(dx));
        UInt128 y = Square(GetMagnitude(dy));
        UInt128 z = Square(GetMagnitude(dz));
        return x + y + z;
    }

    public static double GetChunkCenterDistanceSquared(
        int chunkX,
        int chunkY,
        int chunkZ,
        double cameraX,
        double cameraY,
        double cameraZ,
        int chunkSize)
    {
        if (chunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));

        // Cast before multiplication: int chunk coordinates can overflow when
        // multiplied by the chunk edge before a later conversion to double.
        double halfChunk = chunkSize * 0.5;
        double dx = (double)chunkX * chunkSize + halfChunk - cameraX;
        double dy = (double)chunkY * chunkSize + halfChunk - cameraY;
        double dz = (double)chunkZ * chunkSize + halfChunk - cameraZ;
        return dx * dx + dy * dy + dz * dz;
    }

    private static ulong GetMagnitude(long value) =>
        value >= 0 ? (ulong)value : (ulong)(-(value + 1)) + 1UL;

    private static UInt128 Square(ulong value) =>
        (UInt128)value * value;
}
