namespace VoxelForge.Native;

internal sealed class GpuRangeAllocator
{
    private readonly List<FreeRange> _freeRanges = new();

    public GpuRangeAllocator(int capacity = 0)
    {
        if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        if (capacity > 0) _freeRanges.Add(new FreeRange(0, capacity));
    }

    public int Capacity { get; private set; }

    public bool TryAllocate(int length, out int offset)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        for (int i = 0; i < _freeRanges.Count; i++)
        {
            FreeRange range = _freeRanges[i];
            if (range.Length < length) continue;
            offset = range.Offset;
            if (range.Length == length)
                _freeRanges.RemoveAt(i);
            else
                _freeRanges[i] = new FreeRange(range.Offset + length, range.Length - length);
            return true;
        }

        offset = -1;
        return false;
    }

    public void Free(int offset, int length)
    {
        if (length <= 0) return;
        if (offset < 0 || offset > Capacity - length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        int insertAt = 0;
        while (insertAt < _freeRanges.Count && _freeRanges[insertAt].Offset < offset)
            insertAt++;

        int end = checked(offset + length);
        if (insertAt > 0)
        {
            FreeRange previous = _freeRanges[insertAt - 1];
            int previousEnd = checked(previous.Offset + previous.Length);
            if (previousEnd > offset) throw new InvalidOperationException("GPU range was released more than once.");
            if (previousEnd == offset)
            {
                _freeRanges[insertAt - 1] = new FreeRange(previous.Offset, previous.Length + length);
                MergeNext(insertAt - 1);
                return;
            }
        }

        if (insertAt < _freeRanges.Count)
        {
            FreeRange next = _freeRanges[insertAt];
            if (end > next.Offset) throw new InvalidOperationException("GPU range overlaps an existing free range.");
            if (end == next.Offset)
            {
                _freeRanges[insertAt] = new FreeRange(offset, length + next.Length);
                return;
            }
        }

        _freeRanges.Insert(insertAt, new FreeRange(offset, length));
    }

    public void Grow(int newCapacity)
    {
        if (newCapacity < Capacity) throw new ArgumentOutOfRangeException(nameof(newCapacity));
        if (newCapacity == Capacity) return;
        int previousCapacity = Capacity;
        Capacity = newCapacity;
        Free(previousCapacity, newCapacity - previousCapacity);
    }

    public void Reset()
    {
        _freeRanges.Clear();
        if (Capacity > 0) _freeRanges.Add(new FreeRange(0, Capacity));
    }

    private void MergeNext(int index)
    {
        if (index < 0 || index + 1 >= _freeRanges.Count) return;
        FreeRange current = _freeRanges[index];
        FreeRange next = _freeRanges[index + 1];
        if (current.Offset + current.Length != next.Offset) return;
        _freeRanges[index] = new FreeRange(current.Offset, current.Length + next.Length);
        _freeRanges.RemoveAt(index + 1);
    }

    private readonly record struct FreeRange(int Offset, int Length);
}
