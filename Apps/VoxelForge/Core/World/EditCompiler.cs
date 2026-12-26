namespace VoxelForge.Native;

/// <summary>
/// Everything a bulk edit may touch, as it is now. The column arrays and region
/// descriptors never change; pages are only read while the world revision holds.
/// </summary>
internal sealed class EditSource
{
    /// <summary>Every block column section the edit touches, complete.</summary>
    public readonly Dictionary<ColumnKey, Dictionary<int, RleVoxelRun[]>> Columns = new();
    public Dictionary<Cell, MicroPageData> Pages = new();
    public Dictionary<Cell, LightValue> Lights = new();
    public MicroVoxelRegionDescriptor[] Regions = [];
    public long RegionCells;
}

/// <summary>A clip put at an origin; Materials maps its palette (0 = leave out). Cells in Skip stay as they are.</summary>
internal sealed record ClipStamp(VoxelClip Clip, Cell Origin, ushort[] Materials, IReadOnlySet<Cell>? Skip = null)
{
    public bool Skips(Cell cell) => Skip is not null && Skip.Contains(cell);
}

/// <summary>A bulk edit, applied in this order: boxes erased, block runs, clips.</summary>
internal sealed class EditOps
{
    public readonly List<(Cell Min, Cell Max)> Erase = [];
    /// <summary>Boxes that lose their microvoxels only; a filled box keeps the lights of unchanged blocks.</summary>
    public readonly List<(Cell Min, Cell Max)> EraseMicro = [];
    /// <summary>Cells EraseMicro leaves as they are (the player stands there).</summary>
    public readonly HashSet<Cell> Keep = [];
    /// <summary>Vertical runs of one material (0 removes blocks).</summary>
    public readonly List<(int X, int Z, int StartY, int Length, ushort Material)> Runs = [];
    public readonly List<ClipStamp> Clips = [];
}

/// <summary>The part of the world an edit may write. The 3D Maker room starts at 0.</summary>
internal readonly record struct EditWorld(int Height, int MaxHorizontal, int? Lowest = null)
{
    public int MinHorizontal => Lowest ?? -MaxHorizontal;
    public bool Contains(int x, int z) => x >= MinHorizontal && x <= MaxHorizontal && z >= MinHorizontal && z <= MaxHorizontal;

    /// <summary>True when a box of microvoxels lies inside.</summary>
    public bool ContainsMicro(long minX, long minY, long minZ, long maxX, long maxY, long maxZ) =>
        minX >= MinHorizontal * 16L && maxX <= MaxHorizontal * 16L + 15 && minY >= 0 && maxY < Height * 16L &&
        minZ >= MinHorizontal * 16L && maxZ <= MaxHorizontal * 16L + 15;
}

/// <summary>Turns building operations into the new values of what they change.</summary>
internal static class EditCompiler
{
    private const int MaxColumnSections = 4_000_000;

    /// <summary>The block column sections the operations may write.</summary>
    public static HashSet<ColumnKey> Footprint(EditOps ops, EditWorld world, CancellationToken token = default)
    {
        var keys = new HashSet<ColumnKey>();
        void Box(long minX, long minY, long minZ, long maxX, long maxY, long maxZ)
        {
            minX = Math.Max(minX, world.MinHorizontal); maxX = Math.Min(maxX, world.MaxHorizontal);
            minZ = Math.Max(minZ, world.MinHorizontal); maxZ = Math.Min(maxZ, world.MaxHorizontal);
            minY = Math.Max(minY, 0); maxY = Math.Min(maxY, world.Height - 1);
            if (minX > maxX || minY > maxY || minZ > maxZ) return;
            long count = ((maxX >> 5) - (minX >> 5) + 1) * ((maxY >> 8) - (minY >> 8) + 1) * ((maxZ >> 5) - (minZ >> 5) + 1);
            if (count > MaxColumnSections) throw new ArgumentException("Too big");
            for (long x = minX >> 5; x <= maxX >> 5; x++)
            for (long y = minY >> 8; y <= maxY >> 8; y++)
            for (long z = minZ >> 5; z <= maxZ >> 5; z++)
                keys.Add(new ColumnKey((int)x, (int)y, (int)z));
        }

        foreach ((Cell min, Cell max) in ops.Erase) Box(min.X, min.Y, min.Z, max.X, max.Y, max.Z);
        int seen = 0;
        foreach ((int x, int z, int y, int length, _) in ops.Runs)
        {
            if ((++seen & 4095) == 0) token.ThrowIfCancellationRequested();
            Box(x, y, z, x, (long)y + length - 1, z);
        }
        foreach (ClipStamp stamp in ops.Clips)
        {
            Cell o = stamp.Origin;
            Box(o.X, o.Y, o.Z, (long)o.X + stamp.Clip.SizeX - 1, (long)o.Y + stamp.Clip.SizeY - 1,
                (long)o.Z + stamp.Clip.SizeZ - 1);
        }
        return keys;
    }

    /// <summary>
    /// The target state of every column, page, light and region the operations change.
    /// Pages with at least compactMinimum microvoxels become pattern regions.
    /// </summary>
    public static EditStep Compile(EditSource source, EditOps ops, EditWorld world, int compactMinimum,
        CancellationToken token = default)
    {
        var work = new Work(source, world, token);
        foreach ((Cell min, Cell max) in ops.Erase) work.Erase(min, max);
        foreach ((Cell min, Cell max) in ops.EraseMicro)
            foreach ((Cell from, Cell to) in EditPlanning.Without(min, max, ops.Keep))
                work.EraseMicro(from, to);
        foreach ((int x, int z, int y, int length, ushort material) in ops.Runs)
            work.Write(x, z, y, length, material);
        foreach (ClipStamp stamp in ops.Clips) work.Stamp(stamp, compactMinimum);
        return work.Finish();
    }

    private sealed class Work(EditSource source, EditWorld world, CancellationToken token)
    {
        private readonly Dictionary<ColumnKey, Dictionary<int, RleVoxelRun[]?>> _columns = new();
        private readonly Dictionary<Cell, MicroPageData?> _pages = new();
        private readonly Dictionary<Cell, MicroVoxelRegionDescriptor> _newRegions = new();
        private readonly Dictionary<Cell, LightValue?> _lights = new();
        private readonly HashSet<Cell> _regionCuts = [];
        private MicroVoxelRegionStore? _regions;
        private bool _regionsChanged;
        private int _ticks;
        // A flat fill writes the same column again and again: they all share one result.
        private (RleVoxelRun[]? Before, RleVoxelRun[]? After, int Start, int Length, ushort Material, bool Any) _last;

        private bool HasMicro => source.Pages.Count > 0 || _pages.Count > 0 || source.Regions.Length > 0 || _newRegions.Count > 0;

        private void Tick()
        {
            if ((++_ticks & 4095) == 0) token.ThrowIfCancellationRequested();
        }

        private MicroVoxelRegionStore Regions
        {
            get
            {
                if (_regions is null)
                {
                    _regions = new MicroVoxelRegionStore();
                    _regions.Swap(source.Regions, source.RegionCells);
                }
                return _regions;
            }
        }

        private RleVoxelRun[]? Current(ColumnKey key, int index)
        {
            if (_columns.TryGetValue(key, out Dictionary<int, RleVoxelRun[]?>? column) &&
                column.TryGetValue(index, out RleVoxelRun[]? runs)) return runs;
            // A column that was not captured would be written over blindly.
            return source.Columns[key].GetValueOrDefault(index);
        }

        public void Write(int x, int z, int startY, int length, ushort material)
        {
            Tick();
            if (!world.Contains(x, z)) return;
            int y = Math.Max(0, startY);
            int end = (int)Math.Min(world.Height, (long)startY + length);
            int index = ColumnKey.IndexOf(x, z);
            while (y < end)
            {
                ColumnKey key = ColumnKey.Of(x, y, z);
                int origin = key.Section * ColumnKey.Height;
                int stop = Math.Min(end, origin + ColumnKey.Height);
                RleVoxelRun[]? before = Current(key, index);
                RleVoxelRun[]? after = WriteShared(before, y - origin, stop - y, material);
                if (!ReferenceEquals(before, after))
                {
                    if (!_columns.TryGetValue(key, out Dictionary<int, RleVoxelRun[]?>? column))
                        _columns[key] = column = new Dictionary<int, RleVoxelRun[]?>();
                    column[index] = after;
                    DropWhatTheWriteReplaces(x, z, y, stop, before, origin, material);
                }
                y = stop;
            }
        }

        private RleVoxelRun[]? WriteShared(RleVoxelRun[]? before, int start, int length, ushort material)
        {
            if (_last.Any && _last.Start == start && _last.Length == length && _last.Material == material &&
                RleRuns.Same(_last.Before, before))
                return ReferenceEquals(_last.Before, _last.After) ? before : _last.After;
            RleVoxelRun[]? after = RleRuns.Write(before, start, length, material);
            _last = (before, after, start, length, material, true);
            return after;
        }

        // A changed cell loses its light; a placed block also replaces its microvoxels.
        private void DropWhatTheWriteReplaces(int x, int z, int start, int end, RleVoxelRun[]? before,
            int origin, ushort material)
        {
            bool micro = material != 0 && HasMicro;
            if (!micro && source.Lights.Count == 0 && _lights.Count == 0) return;
            for (int y = start; y < end; y++)
            {
                if (RleRuns.TypeAt(before, y - origin) == material) continue;
                var cell = new Cell(x, y, z);
                if (source.Lights.ContainsKey(cell)) _lights[cell] = null;
                else _lights.Remove(cell);
                if (micro) ClearMicro(cell);
            }
        }

        private void ClearMicro(Cell block)
        {
            if (source.Pages.ContainsKey(block)) _pages[block] = null;
            else _pages.Remove(block);
            _newRegions.Remove(block);
            if (source.Regions.Length > 0) _regionCuts.Add(block);
        }

        public void Erase(Cell min, Cell max)
        {
            // Only what is there: a huge box around a few blocks costs no more than the blocks.
            foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]> column) in source.Columns)
            {
                int originX = key.ChunkX * ColumnKey.Width, originZ = key.ChunkZ * ColumnKey.Width;
                int originY = key.Section * ColumnKey.Height;
                if (originY > max.Y || originY + ColumnKey.Height <= min.Y) continue;
                foreach (int index in column.Keys)
                {
                    int x = originX + index % ColumnKey.Width, z = originZ + index / ColumnKey.Width;
                    if (x < min.X || x > max.X || z < min.Z || z > max.Z) continue;
                    int from = Math.Max(min.Y, originY), to = Math.Min(max.Y, originY + ColumnKey.Height - 1);
                    Write(x, z, from, to - from + 1, 0);
                }
            }

            foreach (Cell cell in source.Lights.Keys)
                if (Inside(cell, min, max)) _lights[cell] = null;
            EraseMicro(min, max);
        }

        private static bool Inside(Cell c, Cell min, Cell max) =>
            c.X >= min.X && c.X <= max.X && c.Y >= min.Y && c.Y <= max.Y && c.Z >= min.Z && c.Z <= max.Z;

        public void EraseMicro(Cell min, Cell max)
        {
            foreach (Cell cell in source.Pages.Keys)
            {
                Tick();
                if (Inside(cell, min, max)) _pages[cell] = null;
            }
            if (source.Regions.Length > 0)
            {
                var box = new MicroVoxelRegionBounds(checked(min.X * 16), checked(min.Y * 16), checked(min.Z * 16),
                    checked(max.X * 16 + 15), checked(max.Y * 16 + 15), checked(max.Z * 16 + 15));
                if (Regions.RemoveOccupied(box) > 0) _regionsChanged = true;
            }
        }

        public void Stamp(ClipStamp stamp, int compactMinimum)
        {
            (VoxelClip clip, Cell origin, ushort[] materials, IReadOnlySet<Cell>? skip) = stamp;
            var skipColumns = skip?.Select(cell => (cell.X - origin.X, cell.Z - origin.Z)).ToHashSet();
            var column = new ushort[clip.SizeY];
            for (int x = 0; x < clip.SizeX; x++)
            for (int z = 0; z < clip.SizeZ; z++)
            {
                if (!clip.ReadColumn(x, z, column)) continue;
                if (skipColumns is not null && skipColumns.Contains((x, z)))
                {
                    for (int y = 0; y < column.Length; y++)
                        if (materials[column[y]] is not 0 and ushort single && !stamp.Skips(new Cell(origin.X + x, origin.Y + y, origin.Z + z)))
                            Write(origin.X + x, origin.Z + z, origin.Y + y, 1, single);
                    continue;
                }
                for (int y = 0; y < column.Length;)
                {
                    ushort material = materials[column[y]];
                    int end = y + 1;
                    while (end < column.Length && materials[column[end]] == material) end++;
                    // Air in a clip keeps what is there.
                    if (material != 0) Write(origin.X + x, origin.Z + z, origin.Y + y, end - y, material);
                    y = end;
                }
            }

            var occupancy = new ulong[MicroPageData.WordCount];
            var pageMaterials = new ushort[MicroPageData.CellCount];
            foreach ((Cell local, ushort[] page) in clip.MicroPages)
            {
                token.ThrowIfCancellationRequested();
                var block = new Cell(origin.X + local.X, origin.Y + local.Y, origin.Z + local.Z);
                if (!world.Contains(block.X, block.Z) || block.Y < 0 || block.Y >= world.Height || stamp.Skips(block)) continue;
                Array.Clear(occupancy);
                Array.Clear(pageMaterials);
                int count = 0;
                for (int i = 0; i < page.Length; i++)
                {
                    ushort material = materials[page[i]];
                    if (material == 0) continue;
                    occupancy[i >> 6] |= 1UL << (i & 63);
                    pageMaterials[i] = material;
                    count++;
                }
                // The microvoxels take the whole block cell.
                Write(block.X, block.Z, block.Y, 1, 0);
                ClearMicro(block);
                if (count == 0) continue;
                if (count >= compactMinimum)
                {
                    int x = block.X * 16, y = block.Y * 16, z = block.Z * 16;
                    _newRegions[block] = MicroVoxelRegionDescriptor.Repeated(
                        new MicroVoxelRegionBounds(x, y, z, x + 15, y + 15, z + 15), x, y, z, occupancy, pageMaterials);
                }
                else _pages[block] = new MicroPageData((ulong[])occupancy.Clone(), (ushort[])pageMaterials.Clone(), count);
            }

            // Lights of written blocks end as the clip has them.
            var lit = new Dictionary<Cell, int>();
            foreach ((Cell cell, int range) in clip.Lights(origin))
                if (!stamp.Skips(cell)) lit[cell] = range;
            foreach (Cell cell in source.Lights.Keys)
            {
                int x = cell.X - origin.X, y = cell.Y - origin.Y, z = cell.Z - origin.Z;
                if ((uint)x >= clip.SizeX || (uint)y >= clip.SizeY || (uint)z >= clip.SizeZ || lit.ContainsKey(cell) || stamp.Skips(cell)) continue;
                if (materials[clip.PaletteIndexAt(x, y, z)] != 0) _lights[cell] = null;
            }
            foreach ((Cell cell, int range) in lit)
                if (world.Contains(cell.X, cell.Z) && cell.Y >= 0 && cell.Y < world.Height &&
                    RleRuns.TypeAt(Current(ColumnKey.Of(cell.X, cell.Y, cell.Z), ColumnKey.IndexOf(cell.X, cell.Z)), cell.Y & 255) != 0)
                    _lights[cell] = new LightValue(true, range);
        }

        public EditStep Finish()
        {
            var step = new EditStep();
            foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) in _columns)
                foreach ((int index, RleVoxelRun[]? runs) in column)
                    if (!RleRuns.Same(source.Columns[key].GetValueOrDefault(index), runs))
                        step.RecordColumn(key, index, runs);
            foreach ((Cell cell, MicroPageData? page) in _pages)
                step.RecordPage(cell, page);
            foreach ((Cell cell, LightValue? light) in _lights)
                if (source.Lights.TryGetValue(cell, out LightValue old) ? light != old : light is not null)
                    step.RecordLight(cell, light);

            if (_regionCuts.Count > 0 && Regions.RegionCount > 0)
            {
                // Only blocks that hold something of a region need cutting.
                var cuts = new List<MicroVoxelRegionBounds>();
                foreach (Cell cell in _regionCuts)
                {
                    Tick();
                    var bounds = new MicroVoxelRegionBounds(cell.X * 16, cell.Y * 16, cell.Z * 16,
                        cell.X * 16 + 15, cell.Y * 16 + 15, cell.Z * 16 + 15);
                    if (Regions.Intersects(bounds)) cuts.Add(bounds);
                }
                if (cuts.Count > 0)
                {
                    Regions.CutPages(cuts);
                    _regionsChanged = true;
                }
            }
            if (_newRegions.Count > 0)
            {
                Regions.AddDescriptors(_newRegions.Values.ToArray());
                _regionsChanged = true;
            }
            if (_regionsChanged)
                step.RecordRegions((MicroVoxelRegionDescriptor[])Regions.CaptureDescriptors(), Regions.OccupiedCount);
            return step;
        }
    }
}

/// <summary>Operations on the run list of one 256 high column; null means all air.</summary>
internal static class RleRuns
{
    public static ushort TypeAt(RleVoxelRun[]? runs, int y)
    {
        if (runs is null) return 0;
        int end = 0;
        foreach (RleVoxelRun run in runs)
        {
            end += run.RunLength;
            if (y < end) return run.VoxelType;
        }
        return 0;
    }

    public static bool Same(RleVoxelRun[]? a, RleVoxelRun[]? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.AsSpan().SequenceEqual(b));

    /// <summary>The runs with [start, start + length) set; the same array when nothing changes.</summary>
    public static RleVoxelRun[]? Write(RleVoxelRun[]? runs, int start, int length, ushort type)
    {
        if (length <= 0) return runs;
        int end = start + length;
        Span<RleVoxelRun> result = stackalloc RleVoxelRun[ColumnKey.Height + 2];
        int count = 0;
        bool changed = false, written = false;
        ReadOnlySpan<RleVoxelRun> source = runs is null
            ? [new RleVoxelRun(0, ColumnKey.Height)]
            : runs;

        static void Add(Span<RleVoxelRun> target, ref int count, ushort type, int length)
        {
            if (length <= 0) return;
            if (count > 0 && target[count - 1].VoxelType == type)
                target[count - 1] = new RleVoxelRun(type, (ushort)(target[count - 1].RunLength + length));
            else
                target[count++] = new RleVoxelRun(type, (ushort)length);
        }

        int y = 0;
        foreach (RleVoxelRun run in source)
        {
            int runEnd = y + run.RunLength;
            if (runEnd <= start || y >= end) Add(result, ref count, run.VoxelType, run.RunLength);
            else
            {
                if (run.VoxelType != type) changed = true;
                Add(result, ref count, run.VoxelType, start - y);
                if (!written)
                {
                    Add(result, ref count, type, length);
                    written = true;
                }
                Add(result, ref count, run.VoxelType, runEnd - end);
            }
            y = runEnd;
        }

        if (!changed) return runs;
        return count == 1 && result[0].VoxelType == 0 ? null : result[..count].ToArray();
    }
}
