using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>
/// Fixed-size slot allocator for one GPU texture pool. The first <c>reserved</c> slots are
/// never handed out (slot 0 means "none"/uniform light). Lowest slots are used first.
/// </summary>
internal sealed class GpuSlotAllocator
{
    private readonly Stack<int> _free = new();
    private readonly HashSet<int> _used = new();

    public GpuSlotAllocator(int capacity, int reserved = 0)
    {
        if (reserved < 0 || capacity < reserved) throw new ArgumentOutOfRangeException(nameof(capacity));
        Reserved = reserved;
        Capacity = reserved;
        Grow(capacity);
    }

    public int Capacity { get; private set; }
    public int Reserved { get; }
    public int UsedCount => _used.Count;
    public int FreeCount => _free.Count;

    public bool TryAllocate(out int slot)
    {
        if (!_free.TryPop(out slot))
        {
            slot = -1;
            return false;
        }
        _used.Add(slot);
        return true;
    }

    public void Free(int slot)
    {
        if (!_used.Remove(slot)) throw new InvalidOperationException($"GPU slot {slot} is not allocated.");
        _free.Push(slot);
    }

    public void Grow(int capacity)
    {
        if (capacity < Capacity) throw new ArgumentOutOfRangeException(nameof(capacity), "Slot pools cannot shrink.");
        // Keep released low slots on top of the stack, above the newly added ones.
        int[] released = _free.ToArray();
        _free.Clear();
        for (int slot = capacity - 1; slot >= Capacity; slot--) _free.Push(slot);
        for (int i = released.Length - 1; i >= 0; i--) _free.Push(released[i]);
        Capacity = capacity;
    }
}

/// <summary>
/// Content-keyed, reference-counted slots. A replacement must acquire its new keys first,
/// upload the ones reported new, swap, and only then release the old keys, so unchanged
/// content is neither freed nor re-uploaded.
/// </summary>
internal sealed class GpuSlotPool<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, (int Slot, int References)> _entries;
    private readonly GpuSlotAllocator _slots;

    public GpuSlotPool(int capacity, int reserved = 0, IEqualityComparer<TKey>? comparer = null)
    {
        _slots = new GpuSlotAllocator(capacity, reserved);
        _entries = new Dictionary<TKey, (int, int)>(comparer);
    }

    public int Capacity => _slots.Capacity;
    public int UsedCount => _slots.UsedCount;
    public int FreeCount => _slots.FreeCount;
    public void Grow(int capacity) => _slots.Grow(capacity);

    public bool TryGetSlot(TKey key, out int slot)
    {
        bool found = _entries.TryGetValue(key, out (int Slot, int References) entry);
        slot = found ? entry.Slot : -1;
        return found;
    }

    public int References(TKey key) => _entries.TryGetValue(key, out var entry) ? entry.References : 0;

    /// <summary>Distinct keys without a slot, i.e. free slots needed to acquire them all.</summary>
    public int CountMissing(IReadOnlyList<TKey> keys)
    {
        var missing = new HashSet<TKey>(_entries.Comparer);
        foreach (TKey key in keys)
            if (!_entries.ContainsKey(key)) missing.Add(key);
        return missing.Count;
    }

    /// <summary>Adds one reference. <paramref name="isNew"/> means the slot needs an upload.</summary>
    public bool TryAcquire(TKey key, out int slot, out bool isNew)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            _entries[key] = (slot = entry.Slot, entry.References + 1);
            isNew = false;
            return true;
        }
        isNew = _slots.TryAllocate(out slot);
        if (isNew) _entries.Add(key, (slot, 1));
        return isNew;
    }

    /// <summary>
    /// Acquires every key or none (returns false; grow and retry). <paramref name="slots"/>
    /// is parallel to keys; <paramref name="newKeys"/> lists indices that need an upload.
    /// </summary>
    public bool TryAcquireAll(IReadOnlyList<TKey> keys, Span<int> slots, List<int> newKeys)
    {
        if (slots.Length < keys.Count) throw new ArgumentException("Slot output is too small.", nameof(slots));
        newKeys.Clear();
        if (CountMissing(keys) > _slots.FreeCount) return false;
        for (int i = 0; i < keys.Count; i++)
        {
            TryAcquire(keys[i], out slots[i], out bool isNew);
            if (isNew) newKeys.Add(i);
        }
        return true;
    }

    /// <summary>
    /// Releases one reference for each key acquired by a transaction. The callback is
    /// invoked only when the final reference frees a slot.
    /// </summary>
    public void ReleaseAll(IReadOnlyList<TKey> keys, Action<int>? onSlotFreed = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (TKey key in keys)
        {
            if (!_entries.TryGetValue(key, out var entry))
                throw new InvalidOperationException("Released a GPU slot key that is not held.");
            if (Release(key)) onSlotFreed?.Invoke(entry.Slot);
        }
    }

    /// <summary>Drops one reference; true when the slot became free.</summary>
    public bool Release(TKey key)
    {
        if (!_entries.TryGetValue(key, out var entry))
            throw new InvalidOperationException("Released a GPU slot key that is not held.");
        if (entry.References > 1)
        {
            _entries[key] = (entry.Slot, entry.References - 1);
            return false;
        }
        _entries.Remove(key);
        _slots.Free(entry.Slot);
        return true;
    }
}

/// <summary>
/// Slot placement in a 3D texture: <c>Columns x Rows</c> boxes per layer of the given
/// box size (shape bits 64x64 of 4x4x2, materials 16x16 of 16^3, light 14x14 of 18^3).
/// </summary>
internal readonly record struct GpuSlotGrid(int Columns, int Rows, int SizeX, int SizeY, int SizeZ)
{
    public int SlotsPerLayer => Columns * Rows;

    public (int X, int Y, int Z) Origin(int slot) =>
        (slot % Columns * SizeX, slot / Columns % Rows * SizeY, slot / SlotsPerLayer * SizeZ);
}
