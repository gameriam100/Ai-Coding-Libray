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
        private readonly MicroVoxelRegionStore _compressedRegions = new();
        private readonly VoxelRegionChangeTracker _regionChanges = new();
        private long _count;

        // Count is logical occupancy across materialized pages and compressed descriptors.
        // Enumeration intentionally yields only materialized cells; it never expands a
        // large descriptor into millions of temporary MicroCell values.
        public event Action<MicroVoxelRegionBounds>? CompressedRegionAdded;
        public event Action? DataReplaced;

        public long Count => checked(_count + _compressedRegions.OccupiedCount);
        /// <summary>Microvoxels kept one by one, outside compressed regions.</summary>
        public long MaterializedCount => _count;
        public bool HasAny => _count != 0 || _compressedRegions.OccupiedCount != 0;
        public int CompressedRegionCount => _compressedRegions.RegionCount;
        public bool IsReadOnly => false;
        public IEnumerable<MicroCell> Keys => EnumerateCells().Select(pair => pair.Key);

        public void AddUniformRegion(MicroVoxelRegionBounds bounds, ushort materialId)
        {
            EnsureNoMaterializedPageOverlap(bounds);
            _compressedRegions.AddUniform(bounds, materialId);
            DataReplaced?.Invoke();
            CompressedRegionAdded?.Invoke(bounds);
        }

        public void AddRepeatedRegion(
            MicroVoxelRegionBounds bounds,
            int patternOriginX,
            int patternOriginY,
            int patternOriginZ,
            ReadOnlySpan<ulong> occupancy,
            ReadOnlySpan<ushort> materials)
        {
            EnsureNoMaterializedPageOverlap(bounds);
            _compressedRegions.AddRepeated(
                bounds, patternOriginX, patternOriginY, patternOriginZ, occupancy, materials);
            DataReplaced?.Invoke();
            if (_compressedRegions.HasOccupiedIn(bounds))
                CompressedRegionAdded?.Invoke(bounds);
        }

        public IReadOnlyList<MicroVoxelRegionDescriptor> CaptureCompressedRegions() =>
            _compressedRegions.CaptureDescriptors();

        /// <summary>
        /// Lazily enumerates materialized pages only. Unlike the legacy dictionary
        /// enumerator, this remains valid while compressed descriptors exist and
        /// never expands or allocates a world-sized temporary cell list.
        /// </summary>
        public IEnumerable<KeyValuePair<MicroCell, ushort>> EnumerateMaterializedCells()
        {
            foreach (KeyValuePair<MicroPageKey, MicroPage> page in _pages)
            foreach (KeyValuePair<MicroCell, ushort> entry in EnumeratePageCells(page.Key, page.Value))
                yield return entry;
        }

        public IReadOnlyList<KeyValuePair<MicroCell, ushort>> CaptureMaterializedCells()
        {
            var cells = new List<KeyValuePair<MicroCell, ushort>>(checked((int)Math.Min(_count, int.MaxValue)));
            foreach (KeyValuePair<MicroCell, ushort> entry in EnumerateMaterializedCells())
                cells.Add(entry);
            return cells;
        }

        /// <summary>
        /// Captures occupied materialized cells intersecting a bounded microvoxel
        /// region by visiting only the 16³ pages that overlap the query.
        /// Compressed descriptors are intentionally returned through their own API.
        /// </summary>
        public IReadOnlyList<KeyValuePair<MicroCell, ushort>> CaptureMaterializedCells(
            MicroVoxelRegionBounds bounds)
        {
            bounds.Validate();
            var cells = new List<KeyValuePair<MicroCell, ushort>>();
            int minPageX = FloorDiv(bounds.MinX, PageEdge);
            int minPageY = FloorDiv(bounds.MinY, PageEdge);
            int minPageZ = FloorDiv(bounds.MinZ, PageEdge);
            int maxPageX = FloorDiv(bounds.MaxX, PageEdge);
            int maxPageY = FloorDiv(bounds.MaxY, PageEdge);
            int maxPageZ = FloorDiv(bounds.MaxZ, PageEdge);

            for (long pageY = minPageY; pageY <= maxPageY; pageY++)
            for (long pageZ = minPageZ; pageZ <= maxPageZ; pageZ++)
            for (long pageX = minPageX; pageX <= maxPageX; pageX++)
            {
                var key = new MicroPageKey((int)pageX, (int)pageY, (int)pageZ);
                if (!_pages.TryGetValue(key, out MicroPage? page))
                    continue;

                foreach (KeyValuePair<MicroCell, ushort> entry in EnumeratePageCells(key, page))
                    if (bounds.Contains(entry.Key.X, entry.Key.Y, entry.Key.Z))
                        cells.Add(entry);
            }

            return cells;
        }

        public void AddCompressedRegion(MicroVoxelRegionDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            EnsureNoMaterializedPageOverlap(descriptor.Bounds);
            _compressedRegions.AddDescriptor(descriptor);
            DataReplaced?.Invoke();
            CompressedRegionAdded?.Invoke(descriptor.Bounds);
        }

        public void AddCompressedRegions(IReadOnlyList<MicroVoxelRegionDescriptor> descriptors)
        {
            ArgumentNullException.ThrowIfNull(descriptors);
            if (descriptors.Count == 0) return;

            foreach (MicroVoxelRegionDescriptor descriptor in descriptors)
            {
                ArgumentNullException.ThrowIfNull(descriptor);
                EnsureNoMaterializedPageOverlap(descriptor.Bounds);
            }

            MicroVoxelRegionDescriptor[] combined =
                _compressedRegions.CaptureDescriptors().Concat(descriptors).ToArray();
            // ReplaceAll validates every overlap and checked occupancy count before
            // publishing the new immutable region snapshot to background readers.
            _compressedRegions.ReplaceAll(combined);
            DataReplaced?.Invoke();
        }

        /// <summary>Frees whole 16³ pages of every region for new regions.</summary>
        public void CutCompressedPages(IReadOnlyList<MicroVoxelRegionBounds> pages)
        {
            _compressedRegions.CutPages(pages);
            DataReplaced?.Invoke();
        }

        public void RestoreCompressedRegions(
            IReadOnlyList<MicroVoxelRegionDescriptor> descriptors,
            bool notifyRenderChunks = false)
        {
            ArgumentNullException.ThrowIfNull(descriptors);
            foreach (MicroVoxelRegionDescriptor descriptor in descriptors)
            {
                ArgumentNullException.ThrowIfNull(descriptor);
                EnsureNoMaterializedPageOverlap(descriptor.Bounds);
            }
            _compressedRegions.ReplaceAll(descriptors);
            DataReplaced?.Invoke();
            if (notifyRenderChunks)
            {
                foreach (MicroVoxelRegionDescriptor descriptor in descriptors)
                    CompressedRegionAdded?.Invoke(descriptor.Bounds);
            }
        }

        public void ClearCompressedRegions()
        {
            _compressedRegions.Clear();
            DataReplaced?.Invoke();
        }

        public IReadOnlyList<MicroVoxelRegionDescriptor> CaptureCompressedRegions(MicroVoxelRegionBounds bounds) =>
            _compressedRegions.CaptureDescriptors(bounds);

        public bool HasCompressedRegionIn(MicroVoxelRegionBounds bounds) =>
            _compressedRegions.HasOccupiedIn(bounds);

        /// <summary>
        /// Removes compressed occupancy intersecting a selection without
        /// expanding its pages. DataReplaced invalidates the canonical hierarchy
        /// so the next read hydrates the new descriptor snapshot.
        /// </summary>
        public long RemoveCompressedRegion(MicroVoxelRegionBounds bounds)
        {
            long removed = _compressedRegions.RemoveOccupied(bounds);
            if (removed > 0)
                DataReplaced?.Invoke();
            return removed;
        }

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
        public bool ContainsBlockPage(int blockX, int blockY, int blockZ)
        {
            var key = new MicroPageKey(blockX, blockY, blockZ);
            return _pages.ContainsKey(key) || _compressedRegions.HasOccupiedIn(GetPageBounds(key));
        }

        public IEnumerable<MicroCell> EnumerateBlockPage(int blockX, int blockY, int blockZ)
        {
            var key = new MicroPageKey(blockX, blockY, blockZ);
            if (!_pages.TryGetValue(key, out MicroPage? page))
                page = MaterializeCompressedPage(key);
            if (page is null)
                yield break;

            foreach (KeyValuePair<MicroCell, ushort> entry in EnumeratePageCells(key, page))
                yield return entry.Key;
        }

        // Enumerate only allocated pages and occupied bits inside an inclusive
        // block-space selection; do not scan unrelated microvoxels in the world.
        public IEnumerable<MicroCell> EnumerateBlockRegion(Cell min, Cell max)
        {
            if (_compressedRegions.RegionCount != 0)
                throw new InvalidOperationException(
                    "Block-region enumeration is not descriptor-aware. Query or materialize bounded pages explicitly.");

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

        /// <summary>
        /// Enumerates only already-materialized microvoxel pages intersecting a
        /// block-space selection. Compressed descriptors remain compressed and
        /// are handled by RemoveCompressedRegion or CaptureCompressedRegions.
        /// </summary>
        public IEnumerable<MicroCell> EnumerateMaterializedBlockRegion(Cell min, Cell max)
        {
            if (min.X > max.X || min.Y > max.Y || min.Z > max.Z || _pages.Count == 0)
                yield break;

            double selectionPageCount =
                ((double)max.X - min.X + 1) *
                ((double)max.Y - min.Y + 1) *
                ((double)max.Z - min.Z + 1);
            if (selectionPageCount <= _pages.Count)
            {
                for (int y = min.Y; y <= max.Y; y++)
                for (int z = min.Z; z <= max.Z; z++)
                for (int x = min.X; x <= max.X; x++)
                {
                    var key = new MicroPageKey(x, y, z);
                    if (!_pages.TryGetValue(key, out MicroPage? page))
                        continue;
                    foreach (KeyValuePair<MicroCell, ushort> entry in EnumeratePageCells(key, page))
                        yield return entry.Key;
                }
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
            if (_compressedRegions.RegionCount != 0)
                throw new InvalidOperationException(
                    "Compressed microvoxel region snapshots are not persisted yet. Use the descriptor-aware project format before committing these regions.");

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
            if (_pages.TryGetValue(key, out MicroPage? page))
            {
                if (page.IsOccupied(index))
                {
                    value = page.Materials[index];
                    return true;
                }
                value = 0;
                return false;
            }

            return _compressedRegions.TryGetMaterial(cell.X, cell.Y, cell.Z, out value);
        }

        public void Add(MicroCell cell, ushort value)
        {
            if (value == 0) throw new ArgumentOutOfRangeException(nameof(value), "Material ID zero is reserved for empty cells.");
            if (ContainsKey(cell)) throw new ArgumentException("A microvoxel already exists at this coordinate.", nameof(cell));
            Set(cell, value);
        }

        public bool Remove(MicroCell cell)
        {
            if (!TryGetValue(cell, out _)) return false;

            GetAddress(cell, out MicroPageKey key, out int index);
            if (!_pages.TryGetValue(key, out MicroPage? page))
                page = MaterializeCompressedPage(key);
            if (page is null || !page.Clear(index))
                throw new InvalidOperationException("A previously occupied microvoxel could not be materialized for removal.");

            _count--;
            _regionChanges.MarkDirty(ToRegionKey(key));
            if (page.Count == 0) _pages.Remove(key);
            return true;
        }

        public void Clear()
        {
            foreach (MicroPageKey key in _pages.Keys) _regionChanges.MarkDirty(ToRegionKey(key));
            _pages.Clear();
            _compressedRegions.Clear();
            _count = 0;
            DataReplaced?.Invoke();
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

        // Legacy collection enumeration is intentionally materialized-page-only.
        // Do not add compressed descriptor expansion here: project/render consumers
        // must opt into a descriptor-aware path rather than allocate one item per cell.
        private IEnumerable<KeyValuePair<MicroCell, ushort>> EnumerateCells()
        {
            if (_compressedRegions.RegionCount != 0)
                throw new InvalidOperationException(
                    "This enumeration path is materialized-page-only. Consume compressed region descriptors explicitly instead of expanding or silently omitting them.");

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

            if (_pages.TryGetValue(key, out MicroPage? page))
            {
                ushort previous = page.IsOccupied(index) ? page.Materials[index] : (ushort)0;
                if (previous == materialId) return;
                if (page.Set(index, materialId)) _count++;
                _regionChanges.MarkDirty(ToRegionKey(key));
                return;
            }

            // Any edit in a compressed region first expands only its containing 16³
            // page. The descriptor is split around that page, leaving all other space
            // compressed and queryable.
            page = MaterializeCompressedPage(key);
            if (page is null)
                _pages.Add(key, page = new MicroPage());

            ushort existing = page.IsOccupied(index) ? page.Materials[index] : (ushort)0;
            if (existing == materialId) return;
            if (page.Set(index, materialId)) _count++;
            _regionChanges.MarkDirty(ToRegionKey(key));
        }

        private MicroPage? MaterializeCompressedPage(MicroPageKey key)
        {
            MicroVoxelPageMaterialization? payload =
                _compressedRegions.MaterializePage(key.X, key.Y, key.Z);
            if (payload is null || payload.Count == 0) return null;

            var page = new MicroPage(payload.Occupancy, payload.Materials, payload.Count);
            _pages.Add(key, page);
            _count = checked(_count + payload.Count);
            return page;
        }

        private void EnsureNoMaterializedPageOverlap(MicroVoxelRegionBounds bounds)
        {
            foreach (MicroPageKey key in _pages.Keys)
            {
                if (bounds.Intersects(GetPageBounds(key)))
                    throw new ArgumentException("A compressed region cannot overlap an existing materialized microvoxel page.", nameof(bounds));
            }
        }

        private static MicroVoxelRegionBounds GetPageBounds(MicroPageKey key)
        {
            long minX = (long)key.X * PageEdge;
            long minY = (long)key.Y * PageEdge;
            long minZ = (long)key.Z * PageEdge;
            return new MicroVoxelRegionBounds(
                checked((int)minX), checked((int)minY), checked((int)minZ),
                checked((int)Math.Min(int.MaxValue, minX + PageEdge - 1L)),
                checked((int)Math.Min(int.MaxValue, minY + PageEdge - 1L)),
                checked((int)Math.Min(int.MaxValue, minZ + PageEdge - 1L)));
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
            public readonly ulong[] Occupancy;
            public readonly ushort[] Materials;
            public int Count { get; private set; }

            public MicroPage()
            {
                Occupancy = new ulong[OccupancyWordCount];
                Materials = new ushort[PageCellCount];
            }

            public MicroPage(ulong[] occupancy, ushort[] materials, int count)
            {
                if (occupancy.Length != OccupancyWordCount || materials.Length != PageCellCount ||
                    count < 0 || count > PageCellCount)
                    throw new ArgumentException("Compressed page payload has invalid dimensions or occupancy count.");
                Occupancy = occupancy;
                Materials = materials;
                Count = count;
            }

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
