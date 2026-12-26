namespace VoxelForge.Native;

internal sealed class GpuRangeAllocator
{
    private readonly List<FreeRange> _freeRanges = new();
    private readonly SortedDictionary<int, int> _allocatedRanges = new();

    public GpuRangeAllocator(int capacity = 0)
    {
        if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        if (capacity > 0) _freeRanges.Add(new FreeRange(0, capacity));
    }

    public int Capacity { get; private set; }
    /// <summary>Bytes in live ranges.</summary>
    public long Used { get; private set; }

    // Ordered live allocations let the renderer preserve only occupied GPU ranges during buffer growth.
    public IEnumerable<KeyValuePair<int, int>> AllocatedRanges => _allocatedRanges;

    public bool CanAllocate(int length)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        for (int i = 0; i < _freeRanges.Count; i++)
            if (_freeRanges[i].Length >= length) return true;
        return false;
    }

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
            _allocatedRanges.Add(offset, length);
            Used += length;
            return true;
        }

        offset = -1;
        return false;
    }

    // Expand or shrink an existing allocation without moving its start offset.
    // Growth succeeds only when the immediately adjacent free range can cover it.
    public bool TryResizeInPlace(int offset, int currentLength, int newLength)
    {
        if (currentLength <= 0) throw new ArgumentOutOfRangeException(nameof(currentLength));
        if (newLength <= 0) throw new ArgumentOutOfRangeException(nameof(newLength));
        if (!_allocatedRanges.TryGetValue(offset, out int allocatedLength) || allocatedLength != currentLength)
            throw new InvalidOperationException("GPU range resize does not match an active allocation.");
        if (newLength == currentLength) return true;

        if (newLength < currentLength)
        {
            _allocatedRanges[offset] = newLength;
            Used -= currentLength - newLength;
            InsertFreeRange(checked(offset + newLength), currentLength - newLength);
            return true;
        }

        int additionalLength = newLength - currentLength;
        int adjacentOffset = checked(offset + currentLength);
        for (int i = 0; i < _freeRanges.Count; i++)
        {
            FreeRange range = _freeRanges[i];
            if (range.Offset != adjacentOffset || range.Length < additionalLength) continue;
            if (range.Length == additionalLength)
                _freeRanges.RemoveAt(i);
            else
                _freeRanges[i] = new FreeRange(range.Offset + additionalLength, range.Length - additionalLength);
            _allocatedRanges[offset] = newLength;
            Used += additionalLength;
            return true;
        }

        return false;
    }

    public void Free(int offset, int length)
    {
        if (length <= 0) return;
        if (!_allocatedRanges.TryGetValue(offset, out int allocatedLength) || allocatedLength != length)
            throw new InvalidOperationException("GPU range release does not match an active allocation.");
        _allocatedRanges.Remove(offset);
        Used -= length;
        InsertFreeRange(offset, length);
    }

    public void Grow(int newCapacity)
    {
        if (newCapacity < Capacity) throw new ArgumentOutOfRangeException(nameof(newCapacity));
        if (newCapacity == Capacity) return;
        int previousCapacity = Capacity;
        Capacity = newCapacity;
        InsertFreeRange(previousCapacity, newCapacity - previousCapacity);
    }

    /// <summary>Drops every range and sets a new, possibly smaller, capacity.</summary>
    public void Reset(int capacity)
    {
        if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        Reset();
    }

    public void Reset()
    {
        _freeRanges.Clear();
        _allocatedRanges.Clear();
        Used = 0;
        if (Capacity > 0) _freeRanges.Add(new FreeRange(0, Capacity));
    }

    private void InsertFreeRange(int offset, int length)
    {
        int insertAt = 0;
        while (insertAt < _freeRanges.Count && _freeRanges[insertAt].Offset < offset)
            insertAt++;

        int end = checked(offset + length);
        if (insertAt > 0)
        {
            FreeRange previous = _freeRanges[insertAt - 1];
            int previousEnd = checked(previous.Offset + previous.Length);
            if (previousEnd > offset) throw new InvalidOperationException("GPU free ranges overlap.");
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
            if (end > next.Offset) throw new InvalidOperationException("GPU free ranges overlap.");
            if (end == next.Offset)
            {
                _freeRanges[insertAt] = new FreeRange(offset, length + next.Length);
                return;
            }
        }

        _freeRanges.Insert(insertAt, new FreeRange(offset, length));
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
