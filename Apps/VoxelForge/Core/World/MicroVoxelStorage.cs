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
    private sealed class MicroVoxelStorage : IEnumerable<KeyValuePair<MicroCell, ushort>>, IVoxelMaterialLookup<MicroCell>
    {
        private const int PageEdge = 16;
        private const int PageCellCount = PageEdge * PageEdge * PageEdge;
        private const int OccupancyWordCount = PageCellCount / 64;
        private readonly Dictionary<MicroPageKey, MicroPage> _pages = new();
        private readonly VoxelRegionChangeTracker _regionChanges = new();
        private int _count;

        public int Count => _count;
        public bool IsReadOnly => false;
        public IEnumerable<MicroCell> Keys => EnumerateCells().Select(pair => pair.Key);

        public ushort this[MicroCell cell]
        {
            get => TryGetValue(cell, out ushort value) ? value :
                throw new KeyNotFoundException($"No microvoxel exists at ({cell.X}, {cell.Y}, {cell.Z}).");
            set => Set(cell, value);
        }

        public ushort GetValueOrDefault(MicroCell cell) =>
            TryGetValue(cell, out ushort value) ? value : (ushort)0;

        public bool ContainsKey(MicroCell cell) => TryGetValue(cell, out _);

        public bool TryGetMaterial(MicroCell cell, out ushort materialId) => TryGetValue(cell, out materialId);

        public bool IsOccupied(MicroCell cell) => ContainsKey(cell);

        // A whole block maps to exactly one 16³ microvoxel page. Querying the
        // page avoids probing all 4,096 coordinates when replacing a full block.
        public bool ContainsBlockPage(int blockX, int blockY, int blockZ) =>
            _pages.ContainsKey(new MicroPageKey(blockX, blockY, blockZ));

        public IEnumerable<MicroCell> EnumerateBlockPage(int blockX, int blockY, int blockZ)
        {
            var key = new MicroPageKey(blockX, blockY, blockZ);
            if (!_pages.TryGetValue(key, out MicroPage? page))
                yield break;

            foreach (KeyValuePair<MicroCell, ushort> entry in EnumeratePageCells(key, page))
                yield return entry.Key;
        }

        // Enumerate only allocated pages and occupied bits inside an inclusive
        // block-space selection; do not scan unrelated microvoxels in the world.
        public IEnumerable<MicroCell> EnumerateBlockRegion(Cell min, Cell max)
        {
            if (min.X > max.X || min.Y > max.Y || min.Z > max.Z || _pages.Count == 0)
                yield break;

            // Choose the smaller index walk: probe selected page coordinates for
            // small regions, or snapshot only matching allocated page keys when
            // the selection covers more pages than the world currently stores.
            double selectionPageCount =
                ((double)max.X - min.X + 1) *
                ((double)max.Y - min.Y + 1) *
                ((double)max.Z - min.Z + 1);
            if (selectionPageCount <= _pages.Count)
            {
                for (int y = min.Y; y <= max.Y; y++)
                for (int z = min.Z; z <= max.Z; z++)
                for (int x = min.X; x <= max.X; x++)
                    foreach (MicroCell cell in EnumerateBlockPage(x, y, z))
                        yield return cell;
                yield break;
            }

            MicroPageKey[] matchingPages = _pages.Keys
                .Where(key => key.X >= min.X && key.X <= max.X &&
                              key.Y >= min.Y && key.Y <= max.Y &&
                              key.Z >= min.Z && key.Z <= max.Z)
                .ToArray();
            foreach (MicroPageKey key in matchingPages)
            {
                if (!_pages.TryGetValue(key, out MicroPage? page))
                    continue;
                foreach (KeyValuePair<MicroCell, ushort> entry in EnumeratePageCells(key, page))
                    yield return entry.Key;
            }
        }

        public IReadOnlyList<VoxelRegionSnapshot<KeyValuePair<MicroCell, ushort>>> CaptureDirtyRegionSnapshots(bool includeAll)
        {
            IEnumerable<MicroPageKey> keys = includeAll
                ? _pages.Keys.Concat(_regionChanges.GetDirtyRegions()
                    .Where(region => region.Resolution == VoxelResolution.MicroVoxel)
                    .Select(region => new MicroPageKey(region.X, region.Y, region.Z))).Distinct()
                : _regionChanges.GetDirtyRegions()
                    .Where(region => region.Resolution == VoxelResolution.MicroVoxel)
                    .Select(region => new MicroPageKey(region.X, region.Y, region.Z));
            var snapshots = new List<VoxelRegionSnapshot<KeyValuePair<MicroCell, ushort>>>();
            foreach (MicroPageKey key in keys)
            {
                var region = ToRegionKey(key);
                var items = _pages.TryGetValue(key, out MicroPage? page)
                    ? EnumeratePageCells(key, page).ToArray()
                    : Array.Empty<KeyValuePair<MicroCell, ushort>>();
                snapshots.Add(new VoxelRegionSnapshot<KeyValuePair<MicroCell, ushort>>(region, _regionChanges.GetVersion(region), items));
            }
            return snapshots;
        }

        public void AcknowledgeDirtyRegionSnapshots(IEnumerable<VoxelRegionSnapshot<KeyValuePair<MicroCell, ushort>>> snapshots)
        {
            foreach (var snapshot in snapshots) _regionChanges.Acknowledge(snapshot.Region, snapshot.Version);
        }

        public void AcknowledgeAllChanges() => _regionChanges.AcknowledgeAll();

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
            _regionChanges.MarkDirty(ToRegionKey(key));
            if (page.Count == 0) _pages.Remove(key);
            return true;
        }

        public void Clear()
        {
            foreach (MicroPageKey key in _pages.Keys) _regionChanges.MarkDirty(ToRegionKey(key));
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
                foreach (var cell in EnumeratePageCells(pair.Key, pair.Value))
                    yield return cell;
        }

        private static IEnumerable<KeyValuePair<MicroCell, ushort>> EnumeratePageCells(MicroPageKey key, MicroPage page)
        {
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

        private void Set(MicroCell cell, ushort materialId)
        {
            if (materialId == 0) { Remove(cell); return; }
            GetAddress(cell, out MicroPageKey key, out int index);
            if (!_pages.TryGetValue(key, out MicroPage? page))
                _pages.Add(key, page = new MicroPage());
            ushort previous = page.IsOccupied(index) ? page.Materials[index] : (ushort)0;
            if (previous == materialId) return;
            if (page.Set(index, materialId)) _count++;
            _regionChanges.MarkDirty(ToRegionKey(key));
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

        private static VoxelRegionKey ToRegionKey(MicroPageKey key) =>
            new(VoxelResolution.MicroVoxel, key.X, key.Y, key.Z);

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
