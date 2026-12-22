using System.Collections.Concurrent;

namespace VoxelForge.Native;

/// <summary>
/// Thread-safe, immutable-per-publication custom-shape collision masks.
/// Player simulation reads this map concurrently with editor-side world changes.
/// </summary>
internal sealed class CustomShapeCollisionMap
{
    private const int ShapeCellCount = 16 * 16 * 16;
    private readonly ConcurrentDictionary<Cell, ReadOnlyMemory<bool>> _shapes = new();

    public int Count => _shapes.Count;

    public void Set(Cell cell, bool[] shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Length != ShapeCellCount)
            throw new ArgumentException("Custom collision masks must contain exactly 16³ cells.", nameof(shape));
        _shapes[cell] = new ReadOnlyMemory<bool>((bool[])shape.Clone());
    }

    public bool Remove(Cell cell) => _shapes.TryRemove(cell, out _);

    public bool TryGetValue(Cell cell, out ReadOnlyMemory<bool> shape) => _shapes.TryGetValue(cell, out shape);

    public void Clear() => _shapes.Clear();
}
