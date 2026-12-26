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

    /// <summary>Replaces a whole 16³ chunk at once (null or empty: nothing occupied).</summary>
    public void SetChunk(Cell chunk, ReadOnlySpan<ulong> words)
    {
        var key = new ChunkKey(chunk.X, chunk.Y, chunk.Z);
        if (words.IndexOfAnyExcept(0UL) < 0)
        {
            _chunks.TryRemove(key, out _);
            return;
        }
        if (words.Length != WordsPerChunk) throw new ArgumentException("A chunk has 64 words.", nameof(words));
        _chunks[key] = System.Runtime.InteropServices.MemoryMarshal.Cast<ulong, long>(words).ToArray();
    }

    public void ClearOccupied(Cell cell)
    {
        if (cell.Y < 0) return;
        if (!_chunks.TryGetValue(GetChunkKey(cell), out long[]? words)) return;

        GetWordAndMask(cell, out int wordIndex, out long mask);
        Interlocked.And(ref words[wordIndex], ~mask);
    }

    // Update a vertical run while looking up the packed chunk storage once per
    // 16-cell Y section instead of once for every voxel in the span.
    public void SetOccupiedVerticalSpan(int x, int z, int startY, int length)
    {
        if (length <= 0) return;

        long endExclusive = (long)startY + length;
        long currentY = Math.Max(0L, startY);
        while (currentY < endExclusive)
        {
            int y = (int)currentY;
            var key = new ChunkKey(x >> ChunkShift, y >> ChunkShift, z >> ChunkShift);
            long sectionEnd = ((long)key.Y + 1) << ChunkShift;
            long segmentEnd = Math.Min(endExclusive, sectionEnd);
            long[] words = _chunks.GetOrAdd(key, static _ => new long[WordsPerChunk]);
            int localX = x & ChunkMask;
            int localZ = z & ChunkMask;

            for (long row = currentY; row < segmentEnd; row++)
            {
                int localIndex = (((int)row & ChunkMask) << 8) | (localZ << 4) | localX;
                Interlocked.Or(ref words[localIndex >> 6], 1L << (localIndex & 63));
            }

            currentY = segmentEnd;
        }
    }

    public void ClearOccupiedVerticalSpan(int x, int z, int startY, int length)
    {
        if (length <= 0) return;

        long endExclusive = (long)startY + length;
        long currentY = Math.Max(0L, startY);
        while (currentY < endExclusive)
        {
            int y = (int)currentY;
            var key = new ChunkKey(x >> ChunkShift, y >> ChunkShift, z >> ChunkShift);
            long sectionEnd = ((long)key.Y + 1) << ChunkShift;
            long segmentEnd = Math.Min(endExclusive, sectionEnd);
            if (_chunks.TryGetValue(key, out long[]? words))
            {
                int localX = x & ChunkMask;
                int localZ = z & ChunkMask;
                for (long row = currentY; row < segmentEnd; row++)
                {
                    int localIndex = (((int)row & ChunkMask) << 8) | (localZ << 4) | localX;
                    Interlocked.And(ref words[localIndex >> 6], ~(1L << (localIndex & 63)));
                }
            }

            currentY = segmentEnd;
        }
    }

    /// <summary>
    /// Clears an inclusive 3D selection from the sparse collision bitset. Only
    /// already-allocated 16³ chunks intersecting the bounds are visited.
    /// </summary>
    public void ClearOccupiedBox(Cell min, Cell max)
    {
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
            throw new ArgumentException("Collision occupancy bounds must be ordered.");
        if (max.Y < 0)
            return;

        min = min with { Y = Math.Max(0, min.Y) };
        ChunkKey first = GetChunkKey(min);
        ChunkKey last = GetChunkKey(max);
        // Visit only chunk keys covered by the requested box. A small selection
        // in a large world must not scan every collision chunk ever allocated.
        for (long chunkY = first.Y; chunkY <= last.Y; chunkY++)
        for (long chunkZ = first.Z; chunkZ <= last.Z; chunkZ++)
        for (long chunkX = first.X; chunkX <= last.X; chunkX++)
        {
            var key = new ChunkKey((int)chunkX, (int)chunkY, (int)chunkZ);
            if (!_chunks.TryGetValue(key, out long[]? words))
                continue;

            int localMinX = key.X == first.X ? min.X & ChunkMask : 0;
            int localMinY = key.Y == first.Y ? min.Y & ChunkMask : 0;
            int localMinZ = key.Z == first.Z ? min.Z & ChunkMask : 0;
            int localMaxX = key.X == last.X ? max.X & ChunkMask : ChunkMask;
            int localMaxY = key.Y == last.Y ? max.Y & ChunkMask : ChunkMask;
            int localMaxZ = key.Z == last.Z ? max.Z & ChunkMask : ChunkMask;
            ClearPackedBox(words,
                localMinX, localMinY, localMinZ,
                localMaxX, localMaxY, localMaxZ);
        }
    }

    private static void ClearPackedBox(
        long[] words,
        int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ)
    {
        if (words.Length < WordsPerChunk ||
            minX > maxX || minY > maxY || minZ > maxZ)
            return;

        int width = maxX - minX + 1;
        ulong rowMask = (1UL << width) - 1UL;
        for (int y = minY; y <= maxY; y++)
        for (int z = minZ; z <= maxZ; z++)
        {
            int start = (y << 8) | (z << 4) | minX;
            int word = start >> 6;
            int shift = start & 63;
            Interlocked.And(ref words[word], unchecked((long)~(rowMask << shift)));

            int spill = shift + width - 64;
            if (spill > 0)
            {
                ulong spillMask = rowMask >> (width - spill);
                Interlocked.And(ref words[word + 1], unchecked((long)~spillMask));
            }
        }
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
            foreach (KeyValuePair<ChunkKey, long[]> entry in _chunks)
            {
                ChunkKey key = entry.Key;
                if (key.X < first.X || key.X > last.X ||
                    key.Y < first.Y || key.Y > last.Y ||
                    key.Z < first.Z || key.Z > last.Z)
                    continue;

                int localMinX = key.X == first.X ? min.X & ChunkMask : 0;
                int localMinY = key.Y == first.Y ? min.Y & ChunkMask : 0;
                int localMinZ = key.Z == first.Z ? min.Z & ChunkMask : 0;
                int localMaxX = key.X == last.X ? max.X & ChunkMask : ChunkMask;
                int localMaxY = key.Y == last.Y ? max.Y & ChunkMask : ChunkMask;
                int localMaxZ = key.Z == last.Z ? max.Z & ChunkMask : ChunkMask;
                if (IntersectsPackedBox(entry.Value,
                    localMinX, localMinY, localMinZ,
                    localMaxX, localMaxY, localMaxZ))
                    return true;
            }
            return false;
        }
        return _chunks.TryGetValue(first, out long[]? words) &&
            IntersectsPackedBox(words,
                min.X & ChunkMask, min.Y & ChunkMask, min.Z & ChunkMask,
                max.X & ChunkMask, max.Y & ChunkMask, max.Z & ChunkMask);
    }

    internal static bool IntersectsPackedBox(long[] words,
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
            ulong firstWord = unchecked((ulong)Volatile.Read(ref words[word]));
            if ((firstWord & (mask << shift)) != 0) return true;
            int spill = shift + width - 64;
            if (spill > 0)
            {
                ulong nextWord = unchecked((ulong)Volatile.Read(ref words[word + 1]));
                if ((nextWord & (mask >> (width - spill))) != 0) return true;
            }
        }
        return false;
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
            if (spill > 0 && (words[word + 1] & (mask >> (width - spill))) != 0)
                return true;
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
