using System.Collections.Concurrent;

namespace VoxelForge.Native;

/// <summary>
/// Thread-safe custom-shape collision masks packed into 64 64-bit words
/// (512 bytes per 16³ shape instead of 4 KiB of bool values).
/// </summary>
internal sealed class CustomShapeCollisionMap
{
    private const int ShapeCellCount = 16 * 16 * 16;
    private const int WordCount = ShapeCellCount / 64;
    private readonly ConcurrentDictionary<Cell, ReadOnlyMemory<ulong>> _shapes = new();

    public int Count => _shapes.Count;

    public void Set(Cell cell, bool[] shape) =>
        SetPacked(cell, CreateSnapshot(shape));

    // A bulk placement can reuse one immutable packed mask for every instance
    // of the same custom block definition instead of allocating 512 bytes and
    // repacking 4,096 occupancy values for each placed block.
    public ReadOnlyMemory<ulong> CreateSnapshot(bool[] shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Length != ShapeCellCount)
            throw new ArgumentException("Custom collision masks must contain exactly 16³ cells.", nameof(shape));

        var packed = new ulong[WordCount];
        for (int index = 0; index < shape.Length; index++)
            if (shape[index])
                packed[index >> 6] |= 1UL << (index & 63);
        return packed;
    }

    public void SetPacked(Cell cell, ReadOnlyMemory<ulong> packed)
    {
        if (packed.Length != WordCount)
            throw new ArgumentException("Packed custom collision masks must contain exactly 64 words.", nameof(packed));
        _shapes[cell] = packed;
    }

    public bool Remove(Cell cell) => _shapes.TryRemove(cell, out _);

    public bool TryGetValue(Cell cell, out ReadOnlyMemory<ulong> shape) => _shapes.TryGetValue(cell, out shape);

    public void Clear() => _shapes.Clear();
}
