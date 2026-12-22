using System.Collections.Concurrent;
using System.Threading;

namespace VoxelForge.Native;

internal readonly record struct Cell(int X, int Y, int Z);

/// <summary>
/// Sparse, chunked collision occupancy. Each 16x16x16 chunk stores 4096 cells
/// in 64 machine words, reducing dictionary entries from one per block to one
/// per occupied chunk. Atomic bit updates allow the UI/edit thread to update
/// occupancy while the player simulation reads it.
/// </summary>
internal sealed class CollisionOccupancyMap
{
    private const int ChunkShift = 4;
    private const int ChunkMask = (1 << ChunkShift) - 1;
    private const int WordsPerChunk = 64;

    private readonly ConcurrentDictionary<ChunkKey, long[]> _chunks = new();

    public void SetOccupied(Cell cell)
    {
        if (cell.Y < 0) return;

        ChunkKey key = GetChunkKey(cell);
        long[] words = _chunks.GetOrAdd(key, static _ => new long[WordsPerChunk]);
        GetWordAndMask(cell, out int wordIndex, out long mask);
        Interlocked.Or(ref words[wordIndex], mask);
    }

    public void ClearOccupied(Cell cell)
    {
        if (cell.Y < 0) return;
        if (!_chunks.TryGetValue(GetChunkKey(cell), out long[]? words)) return;

        GetWordAndMask(cell, out int wordIndex, out long mask);
        Interlocked.And(ref words[wordIndex], ~mask);
    }

    public bool IsOccupied(Cell cell)
    {
        if (cell.Y < 0) return false;
        if (!_chunks.TryGetValue(GetChunkKey(cell), out long[]? words)) return false;

        GetWordAndMask(cell, out int wordIndex, out long mask);
        return (Volatile.Read(ref words[wordIndex]) & mask) != 0;
    }

    /// <summary>Tests an inclusive microcell AABB using row-wise packed masks.</summary>
    public bool IntersectsOccupiedBox(Cell min, Cell max)
    {
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z || max.Y < 0) return false;
        min = min with { Y = Math.Max(0, min.Y) };
        ChunkKey first = GetChunkKey(min);
        ChunkKey last = GetChunkKey(max);
        if (first != last)
        {
            for (int x = min.X; x <= max.X; x++)
            for (int y = min.Y; y <= max.Y; y++)
            for (int z = min.Z; z <= max.Z; z++)
                if (IsOccupied(new Cell(x, y, z))) return true;
            return false;
        }
        return _chunks.TryGetValue(first, out long[]? words) &&
            IntersectsPackedBox(System.Runtime.InteropServices.MemoryMarshal.Cast<long, ulong>(words),
                min.X & ChunkMask, min.Y & ChunkMask, min.Z & ChunkMask,
                max.X & ChunkMask, max.Y & ChunkMask, max.Z & ChunkMask);
    }

    internal static bool IntersectsPackedBox(ReadOnlySpan<ulong> words,
        int minX, int minY, int minZ, int maxX, int maxY, int maxZ)
    {
        if (words.Length < WordsPerChunk || minX > maxX || minY > maxY || minZ > maxZ)
            return false;
        for (int y = minY; y <= maxY; y++)
        for (int z = minZ; z <= maxZ; z++)
        {
            int start = (y << 8) | (z << 4) | minX;
            int word = start >> 6;
            int shift = start & 63;
            int width = maxX - minX + 1;
            ulong mask = (1UL << width) - 1UL;
            if ((words[word] & (mask << shift)) != 0) return true;
            int spill = shift + width - 64;
            if (spill > 0 && (words[word + 1] & (mask >> (width - spill))) != 0) return true;
        }
        return false;
    }

    public void Clear() => _chunks.Clear();

    private static ChunkKey GetChunkKey(Cell cell) => new(
        cell.X >> ChunkShift,
        cell.Y >> ChunkShift,
        cell.Z >> ChunkShift);

    private static void GetWordAndMask(Cell cell, out int wordIndex, out long mask)
    {
        int localIndex = ((cell.Y & ChunkMask) << 8) |
                         ((cell.Z & ChunkMask) << 4) |
                         (cell.X & ChunkMask);
        wordIndex = localIndex >> 6;
        mask = 1L << (localIndex & 63);
    }

    private readonly record struct ChunkKey(int X, int Y, int Z);
}
