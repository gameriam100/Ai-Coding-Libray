using System.Collections;

namespace VoxelForge.Native;

/// <summary>One 32x256x32 column section of the block storage.</summary>
internal readonly record struct ColumnKey(int ChunkX, int Section, int ChunkZ)
{
    public const int Width = 32, Height = 256;

    public static ColumnKey Of(int x, int y, int z) => new(x >> 5, y >> 8, z >> 5);
    /// <summary>Index of the x/z column inside its section.</summary>
    public static int IndexOf(int x, int z) => (z & 31) * Width + (x & 31);
}

internal readonly record struct LightValue(bool Enabled, int Range);

/// <summary>
/// A 16x16x16 page of single microvoxels, indexed (y * 16 + z) * 16 + x (the layout of
/// pattern regions, clip pages and collision words).
/// </summary>
internal sealed class MicroPageData
{
    public const int CellCount = 4096, WordCount = 64;
    public readonly ulong[] Occupancy;
    public readonly ushort[] Materials;
    public int Count { get; private set; }

    public MicroPageData()
    {
        Occupancy = new ulong[WordCount];
        Materials = new ushort[CellCount];
    }

    public MicroPageData(ulong[] occupancy, ushort[] materials, int count)
    {
        if (occupancy.Length != WordCount || materials.Length != CellCount || count < 0 || count > CellCount)
            throw new ArgumentException("A microvoxel page has 4096 cells.");
        Occupancy = occupancy;
        Materials = materials;
        Count = count;
    }

    public bool IsOccupied(int index) => (Occupancy[index >> 6] & (1UL << (index & 63))) != 0;

    public bool Set(int index, ushort materialId)
    {
        bool wasOccupied = IsOccupied(index);
        Materials[index] = materialId;
        if (!wasOccupied)
        {
            Occupancy[index >> 6] |= 1UL << (index & 63);
            Count++;
        }
        return !wasOccupied;
    }

    public bool Clear(int index)
    {
        if (!IsOccupied(index)) return false;
        Occupancy[index >> 6] &= ~(1UL << (index & 63));
        Materials[index] = 0;
        Count--;
        return true;
    }

    public MicroPageData Clone() => new((ulong[])Occupancy.Clone(), (ushort[])Materials.Clone(), Count);
}

/// <summary>
/// The values of everything one edit step changed: block columns, microvoxel pages,
/// pattern regions and block lights. Used two ways: as a journal the storages fill with
/// the old values (undo keeps only what changed), and as the target of an edit that is
/// swapped in. A missing key means "unchanged"; a null value means "nothing there".
/// </summary>
internal sealed class EditStep
{
    public readonly Dictionary<ColumnKey, Dictionary<int, RleVoxelRun[]?>> Columns = new();
    public readonly Dictionary<Cell, MicroPageData?> Pages = new();
    public readonly Dictionary<Cell, LightValue?> Lights = new();
    public MicroVoxelRegionDescriptor[]? Regions;
    public long RegionCells;

    // Column tables a copy reads too: copied before something is added to one.
    private readonly HashSet<ColumnKey> _shared = [];

    public bool IsEmpty => Columns.Count == 0 && Pages.Count == 0 && Lights.Count == 0 && Regions is null;

    public int ColumnCount
    {
        get
        {
            int count = 0;
            foreach (Dictionary<int, RleVoxelRun[]?> column in Columns.Values) count += column.Count;
            return count;
        }
    }

    // The first value recorded is the one before the step; later writes keep it.
    public void RecordColumn(ColumnKey key, int index, RleVoxelRun[]? runs)
    {
        if (!Columns.TryGetValue(key, out Dictionary<int, RleVoxelRun[]?>? column))
            Columns[key] = column = new Dictionary<int, RleVoxelRun[]?>();
        else if (column.ContainsKey(index)) return;
        else column = Own(key, column);
        column.Add(index, runs);
    }

    private Dictionary<int, RleVoxelRun[]?> Own(ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) =>
        _shared.Remove(key) ? Columns[key] = new Dictionary<int, RleVoxelRun[]?>(column) : column;

    /// <summary><see cref="RecordColumn"/> for a whole section; the dictionary becomes the step's.</summary>
    public void RecordColumns(ColumnKey key, Dictionary<int, RleVoxelRun[]?> old)
    {
        if (!Columns.TryGetValue(key, out Dictionary<int, RleVoxelRun[]?>? column))
            Columns[key] = old;
        else
            foreach ((int index, RleVoxelRun[]? runs) in old) RecordColumn(key, index, runs);
    }

    public bool HasPage(Cell key) => Pages.ContainsKey(key);
    public void RecordPage(Cell key, MicroPageData? page) => Pages.TryAdd(key, page);
    public void RecordLight(Cell cell, LightValue? value) => Lights.TryAdd(cell, value);

    public void RecordRegions(MicroVoxelRegionDescriptor[] regions, long cells)
    {
        if (Regions is not null) return;
        Regions = regions;
        RegionCells = cells;
    }

    /// <summary>How much there is to swap, to choose between doing it at once or on a worker.</summary>
    public int Size => ColumnCount + 64 * Pages.Count + Lights.Count + (Regions?.Length ?? 0);

    /// <summary>Heap kept alive by the old values of this step, without the pattern regions.</summary>
    public long OwnBytes()
    {
        long bytes = 200 + 40L * Lights.Count;
        foreach (Dictionary<int, RleVoxelRun[]?> column in Columns.Values)
        {
            bytes += 120;
            foreach (RleVoxelRun[]? runs in column.Values)
                bytes += 24 + (runs is not null ? 24 + 4L * runs.Length : 0);
        }
        foreach (MicroPageData? page in Pages.Values)
            bytes += 32 + (page is not null ? 8_900 : 0);
        return bytes;
    }

    /// <summary>
    /// The same values, unaffected by what either records later. The column tables are
    /// shared until then: a wide step is copied at once.
    /// </summary>
    public EditStep Copy()
    {
        var copy = new EditStep { Regions = Regions, RegionCells = RegionCells };
        foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) in Columns)
        {
            copy.Columns.Add(key, column);
            copy._shared.Add(key);
            _shared.Add(key);
        }
        foreach ((Cell cell, MicroPageData? page) in Pages) copy.Pages.Add(cell, page);
        foreach ((Cell cell, LightValue? light) in Lights) copy.Lights.Add(cell, light);
        return copy;
    }
}

/// <summary>
/// A dictionary that reports the old value before each change, so block lights can be
/// part of an undo step although many places write them.
/// </summary>
internal sealed class JournaledDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>
    where TKey : notnull
    where TValue : struct
{
    private readonly Dictionary<TKey, TValue> _items = new();

    /// <summary>Called with the old value (null: absent) before a key changes.</summary>
    public Action<TKey, TValue?>? Changing;

    public int Count => _items.Count;
    public IEnumerable<TKey> Keys => _items.Keys;
    public IEnumerable<TValue> Values => _items.Values;
    public bool ContainsKey(TKey key) => _items.ContainsKey(key);
    public bool TryGetValue(TKey key, out TValue value) => _items.TryGetValue(key, out value);

    public TValue this[TKey key]
    {
        get => _items[key];
        set
        {
            Changing?.Invoke(key, _items.TryGetValue(key, out TValue old) ? old : null);
            _items[key] = value;
        }
    }

    public bool Remove(TKey key)
    {
        if (!_items.Remove(key, out TValue old)) return false;
        Changing?.Invoke(key, old);
        return true;
    }

    /// <summary>
    /// Sets (null: removes) the given keys. <paramref name="starting"/> runs once, before the
    /// first write and only when something differs: the place to start an undo step.
    /// </summary>
    public void SetAll(IEnumerable<TKey> keys, TValue? value, Action starting)
    {
        bool started = false;
        foreach (TKey key in keys)
        {
            if (_items.TryGetValue(key, out TValue old)
                ? value is { } same && EqualityComparer<TValue>.Default.Equals(old, same)
                : value is null) continue;
            if (!started) { starting(); started = true; }
            if (value is { } next) this[key] = next;
            else Remove(key);
        }
    }

    public void Clear()
    {
        if (Changing is not null)
            foreach (KeyValuePair<TKey, TValue> pair in _items) Changing(pair.Key, pair.Value);
        _items.Clear();
    }

    public Dictionary<TKey, TValue> Copy() => new(_items);
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
}
