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
        if (cell.X < 0 || cell.Y < 0 || cell.Z < 0) return;

        ChunkKey key = GetChunkKey(cell);
        long[] words = _chunks.GetOrAdd(key, static _ => new long[WordsPerChunk]);
        GetWordAndMask(cell, out int wordIndex, out long mask);
        Interlocked.Or(ref words[wordIndex], mask);
    }

    public void ClearOccupied(Cell cell)
    {
        if (cell.X < 0 || cell.Y < 0 || cell.Z < 0) return;
        if (!_chunks.TryGetValue(GetChunkKey(cell), out long[]? words)) return;

        GetWordAndMask(cell, out int wordIndex, out long mask);
        Interlocked.And(ref words[wordIndex], ~mask);
    }

    public bool IsOccupied(Cell cell)
    {
        if (cell.X < 0 || cell.Y < 0 || cell.Z < 0) return false;
        if (!_chunks.TryGetValue(GetChunkKey(cell), out long[]? words)) return false;

        GetWordAndMask(cell, out int wordIndex, out long mask);
        return (Volatile.Read(ref words[wordIndex]) & mask) != 0;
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
