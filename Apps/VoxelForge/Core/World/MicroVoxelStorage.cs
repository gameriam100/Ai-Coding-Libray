using System.Collections;
using System.IO;

namespace VoxelForge.Native;

public partial class MainWindow
{
    /// <summary>
    /// Sparse collection of 16x16x16 microvoxel pages. Each allocated page uses
    /// a bitset for occupancy and a contiguous ushort array for material IDs.
    /// Coordinates are global microvoxel coordinates; floor division is required
    /// so negative X/Z coordinates map to the correct page.
    /// </summary>
    private sealed class MicroVoxelStorage : IEnumerable<KeyValuePair<MicroCell, ushort>>
    {
        private const int PageEdge = 16;
        private const int PageCellCount = PageEdge * PageEdge * PageEdge;
        private const int OccupancyWordCount = PageCellCount / 64;
        private readonly Dictionary<MicroPageKey, MicroPage> _pages = new();
        private int _count;

        public int Count => _count;
        public bool IsReadOnly => false;
        public ICollection<MicroCell> Keys => EnumerateCells().Select(pair => pair.Key).ToArray();
        public ICollection<ushort> Values => EnumerateCells().Select(pair => pair.Value).ToArray();

        public ushort this[MicroCell cell]
        {
            get => TryGetValue(cell, out ushort value) ? value :
                throw new KeyNotFoundException($"No microvoxel exists at ({cell.X}, {cell.Y}, {cell.Z}).");
            set => Set(cell, value);
        }

        public ushort GetValueOrDefault(MicroCell cell) =>
            TryGetValue(cell, out ushort value) ? value : (ushort)0;

        public bool ContainsKey(MicroCell cell) => TryGetValue(cell, out _);

        public bool TryGetValue(MicroCell cell, out ushort value)
        {
            GetAddress(cell, out MicroPageKey key, out int index);
            if (_pages.TryGetValue(key, out MicroPage? page) && page.IsOccupied(index))
            {
                value = page.Materials[index];
                return true;
            }
            value = 0;
            return false;
        }

        public void Add(MicroCell cell, ushort value)
        {
            if (value == 0) throw new ArgumentOutOfRangeException(nameof(value), "Material ID zero is reserved for empty cells.");
            if (ContainsKey(cell)) throw new ArgumentException("A microvoxel already exists at this coordinate.", nameof(cell));
            Set(cell, value);
        }

        public bool Remove(MicroCell cell)
        {
            GetAddress(cell, out MicroPageKey key, out int index);
            if (!_pages.TryGetValue(key, out MicroPage? page) || !page.Clear(index)) return false;
            _count--;
            if (page.Count == 0) _pages.Remove(key);
            return true;
        }

        public void Clear()
        {
            _pages.Clear();
            _count = 0;
        }

        public bool Contains(KeyValuePair<MicroCell, ushort> item) =>
            TryGetValue(item.Key, out ushort value) && value == item.Value;

        public void Add(KeyValuePair<MicroCell, ushort> item) => Add(item.Key, item.Value);
        public bool Remove(KeyValuePair<MicroCell, ushort> item) => Contains(item) && Remove(item.Key);
        public void CopyTo(KeyValuePair<MicroCell, ushort>[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            foreach (var item in this) array[arrayIndex++] = item;
        }

        public IEnumerator<KeyValuePair<MicroCell, ushort>> GetEnumerator() => EnumerateCells().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private IEnumerable<KeyValuePair<MicroCell, ushort>> EnumerateCells()
        {
            foreach (var pair in _pages)
            {
                MicroPageKey key = pair.Key;
                MicroPage page = pair.Value;
                for (int wordIndex = 0; wordIndex < OccupancyWordCount; wordIndex++)
                {
                    ulong bits = page.Occupancy[wordIndex];
                    while (bits != 0)
                    {
                        int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                        int index = (wordIndex << 6) + bit;
                        int localX = index % PageEdge;
                        int localZ = (index / PageEdge) % PageEdge;
                        int localY = index / (PageEdge * PageEdge);
                        yield return new KeyValuePair<MicroCell, ushort>(
                            new MicroCell(key.X * PageEdge + localX, key.Y * PageEdge + localY, key.Z * PageEdge + localZ),
                            page.Materials[index]);
                        bits &= bits - 1;
                    }
                }
            }
        }

        private void Set(MicroCell cell, ushort materialId)
        {
            if (materialId == 0) { Remove(cell); return; }
            GetAddress(cell, out MicroPageKey key, out int index);
            if (!_pages.TryGetValue(key, out MicroPage? page))
                _pages.Add(key, page = new MicroPage());
            if (page.Set(index, materialId)) _count++;
        }

        private static void GetAddress(MicroCell cell, out MicroPageKey key, out int index)
        {
            int pageX = FloorDiv(cell.X, PageEdge);
            int pageY = FloorDiv(cell.Y, PageEdge);
            int pageZ = FloorDiv(cell.Z, PageEdge);
            int localX = FloorMod(cell.X, PageEdge);
            int localY = FloorMod(cell.Y, PageEdge);
            int localZ = FloorMod(cell.Z, PageEdge);
            key = new MicroPageKey(pageX, pageY, pageZ);
            index = (localY * PageEdge + localZ) * PageEdge + localX;
        }

        private static int FloorDiv(int value, int divisor)
        {
            int quotient = value / divisor;
            int remainder = value % divisor;
            return remainder < 0 ? quotient - 1 : quotient;
        }

        private static int FloorMod(int value, int divisor)
        {
            int remainder = value % divisor;
            return remainder < 0 ? remainder + divisor : remainder;
        }

        private readonly record struct MicroPageKey(int X, int Y, int Z);

        private sealed class MicroPage
        {
            public readonly ulong[] Occupancy = new ulong[OccupancyWordCount];
            public readonly ushort[] Materials = new ushort[PageCellCount];
            public int Count { get; private set; }

            public bool IsOccupied(int index) =>
                (Occupancy[index >> 6] & (1UL << (index & 63))) != 0;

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
        }
    }
}
