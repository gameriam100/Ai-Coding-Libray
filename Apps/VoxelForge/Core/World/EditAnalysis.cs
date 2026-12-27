namespace VoxelForge.Native;

/// <summary>
/// What an edit means for everything derived from the voxels: the render chunks to
/// rebuild, their new block index and collision bits, and counts for the limits.
/// Computed off the UI thread from the source and the target of the edit.
/// </summary>
internal sealed class EditAnalysis
{
    private const int Edge = 16;

    public long BlocksAdded, BlocksRemoved, SingleMicroDelta;
    /// <summary>Per changed 16³ chunk its new vertical spans, sorted by x, z, y.</summary>
    public readonly Dictionary<Cell, List<RleVoxelSpan>> Spans = new();
    /// <summary>Per changed chunk its collision bits, (y * 16 + z) * 16 + x.</summary>
    public readonly Dictionary<Cell, ulong[]> Collision = new();
    /// <summary>Changed cells that had or get a custom shape, with the new type.</summary>
    public readonly List<(Cell Cell, ushort Type)> CustomCells = [];
    public readonly List<Cell> ChangedCellSample = [];
    /// <summary>Chunks that hold a change (Primary) or see one (Dirty).</summary>
    public readonly HashSet<Cell> Primary = [], Dirty = [];
    /// <summary>Chunks close enough for skylight under roofs to change.</summary>
    public readonly HashSet<Cell> LightNear = [];
    /// <summary>Per chunk with changed pages, the single-voxel pages it holds now.</summary>
    public readonly Dictionary<Cell, List<(Cell Block, MicroPageData Page)>> MicroChunks = new();
    /// <summary>Changed pattern regions too large to list chunk by chunk.</summary>
    public readonly List<MicroVoxelRegionBounds> LargeRegionChanges = [];
    public bool RegionsChanged;

    private readonly int _lightPadding, _chunksHigh;
    private readonly Dictionary<Cell, Bounds> _changed = new();

    private struct Bounds
    {
        public int MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
    }

    private EditAnalysis(int height, int lightPadding)
    {
        _chunksHigh = (height + Edge - 1) / Edge;
        _lightPadding = lightPadding;
    }

    public static EditAnalysis Analyze(EditSource source, EditStep target, int worldHeight, int lightPadding,
        IReadOnlySet<ushort> customShapes, CancellationToken token = default)
    {
        var result = new EditAnalysis(worldHeight, lightPadding);
        result.Blocks(source, target, customShapes, token);
        result.ChunkIndex(source, target, token);
        result.Micro(source, target, token);
        foreach (Cell cell in target.Lights.Keys)
        {
            // A light reaches into the neighbouring chunks.
            var chunk = new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4);
            result.Primary.Add(chunk);
            result.AddDirty(chunk.X - 1, chunk.Y - 1, chunk.Z - 1, chunk.X + 1, chunk.Y + 1, chunk.Z + 1, result.Dirty);
        }
        result.Primary.RemoveWhere(chunk => chunk.Y < 0 || chunk.Y >= result._chunksHigh);
        result.Dirty.UnionWith(result.Primary);
        return result;
    }

    private void Blocks(EditSource source, EditStep target, IReadOnlySet<ushort> customShapes, CancellationToken token)
    {
        foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) in target.Columns)
        {
            token.ThrowIfCancellationRequested();
            Dictionary<int, RleVoxelRun[]> old = source.Columns[key];
            int originY = key.Section * ColumnKey.Height;
            foreach ((int index, RleVoxelRun[]? runs) in column)
            {
                RleVoxelRun[]? before = old.GetValueOrDefault(index);
                int x = key.ChunkX * ColumnKey.Width + index % ColumnKey.Width;
                int z = key.ChunkZ * ColumnKey.Width + index / ColumnKey.Width;
                int y = 0, a = 0, b = 0;
                int aEnd = before is null ? ColumnKey.Height : before[0].RunLength;
                int bEnd = runs is null ? ColumnKey.Height : runs[0].RunLength;
                while (y < ColumnKey.Height)
                {
                    int end = Math.Min(aEnd, bEnd);
                    ushort was = before is null ? (ushort)0 : before[a].VoxelType;
                    ushort now = runs is null ? (ushort)0 : runs[b].VoxelType;
                    if (was != now)
                    {
                        int length = end - y;
                        if (was == 0) BlocksAdded += length;
                        else if (now == 0) BlocksRemoved += length;
                        Changed(x, originY + y, originY + end, z);
                        if (ChangedCellSample.Count < 64) ChangedCellSample.Add(new Cell(x, originY + y, z));
                        if (customShapes.Contains(was) || customShapes.Contains(now))
                            for (int cy = y; cy < end; cy++)
                                CustomCells.Add((new Cell(x, originY + cy, z), now));
                    }
                    y = end;
                    if (y >= ColumnKey.Height) break;
                    if (y >= aEnd) aEnd += before![++a].RunLength;
                    if (y >= bEnd) bEnd += runs![++b].RunLength;
                }
            }
        }

        foreach ((Cell chunk, Bounds b) in _changed)
        {
            Primary.Add(chunk);
            // Faces and corner shading of the neighbours that touch the change.
            int x = chunk.X * Edge, y = chunk.Y * Edge, z = chunk.Z * Edge;
            AddDirty((x + b.MinX - 1) >> 4, (y + b.MinY - 1) >> 4, (z + b.MinZ - 1) >> 4,
                (x + b.MaxX + 1) >> 4, (y + b.MaxY + 1) >> 4, (z + b.MaxZ + 1) >> 4, Dirty);
            int p = _lightPadding;
            AddDirty((x + b.MinX - p) >> 4, (y + b.MinY - p) >> 4, (z + b.MinZ - p) >> 4,
                (x + b.MaxX + p) >> 4, (y + b.MaxY + p) >> 4, (z + b.MaxZ + p) >> 4, LightNear);
        }
    }

    private void Changed(int x, int startY, int endY, int z)
    {
        int lx = x & 15, lz = z & 15;
        for (int chunkY = startY >> 4; chunkY <= (endY - 1) >> 4; chunkY++)
        {
            var key = new Cell(x >> 4, chunkY, z >> 4);
            int low = Math.Max(0, startY - chunkY * Edge), high = Math.Min(Edge - 1, endY - 1 - chunkY * Edge);
            if (!_changed.TryGetValue(key, out Bounds b))
                b = new Bounds { MinX = lx, MinY = low, MinZ = lz, MaxX = lx, MaxY = high, MaxZ = lz };
            else
            {
                b.MinX = Math.Min(b.MinX, lx); b.MaxX = Math.Max(b.MaxX, lx);
                b.MinY = Math.Min(b.MinY, low); b.MaxY = Math.Max(b.MaxY, high);
                b.MinZ = Math.Min(b.MinZ, lz); b.MaxZ = Math.Max(b.MaxZ, lz);
            }
            _changed[key] = b;
        }
    }

    private void AddDirty(int minX, int minY, int minZ, int maxX, int maxY, int maxZ, HashSet<Cell> into)
    {
        for (int x = minX; x <= maxX; x++)
        for (int y = Math.Max(0, minY); y <= Math.Min(_chunksHigh - 1, maxY); y++)
        for (int z = minZ; z <= maxZ; z++)
            into.Add(new Cell(x, y, z));
    }

    // The new block index of every changed chunk, from all of its 16 x 16 columns.
    private void ChunkIndex(EditSource source, EditStep target, CancellationToken token)
    {
        foreach (Cell chunk in _changed.Keys)
        {
            token.ThrowIfCancellationRequested();
            var key = new ColumnKey(chunk.X >> 1, chunk.Y >> 4, chunk.Z >> 1);
            source.Columns.TryGetValue(key, out Dictionary<int, RleVoxelRun[]>? old);
            target.Columns.TryGetValue(key, out Dictionary<int, RleVoxelRun[]?>? changed);
            var spans = new List<RleVoxelSpan>();
            var bits = new ulong[MicroPageData.WordCount];
            int baseY = chunk.Y * Edge - key.Section * ColumnKey.Height;
            for (int lx = 0; lx < Edge; lx++)
            for (int lz = 0; lz < Edge; lz++)
            {
                int x = chunk.X * Edge + lx, z = chunk.Z * Edge + lz;
                int index = ColumnKey.IndexOf(x, z);
                RleVoxelRun[]? runs = null;
                if (changed is null || !changed.TryGetValue(index, out runs)) runs = old?.GetValueOrDefault(index);
                if (runs is null) continue;
                int start = 0;
                foreach (RleVoxelRun run in runs)
                {
                    int end = start + run.RunLength;
                    int from = Math.Max(start, baseY), to = Math.Min(end, baseY + Edge);
                    if (run.VoxelType != 0 && to > from)
                    {
                        spans.Add(new RleVoxelSpan(x, z, key.Section * ColumnKey.Height + from, to - from, run.VoxelType));
                        for (int y = from - baseY; y < to - baseY; y++)
                        {
                            int bit = (y << 8) | (lz << 4) | lx;
                            bits[bit >> 6] |= 1UL << (bit & 63);
                        }
                    }
                    start = end;
                    if (start >= baseY + Edge) break;
                }
            }
            Spans[chunk] = spans;
            Collision[chunk] = bits;
        }
    }

    private void Micro(EditSource source, EditStep target, CancellationToken token)
    {
        foreach ((Cell block, MicroPageData? page) in target.Pages)
        {
            SingleMicroDelta += (page?.Count ?? 0) - (source.Pages.GetValueOrDefault(block)?.Count ?? 0);
            var chunk = new Cell(block.X >> 4, block.Y >> 4, block.Z >> 4);
            MicroChunks.TryAdd(chunk, []);
            Primary.Add(chunk);
            AddDirty((block.X * Edge - 1) >> 8, (block.Y * Edge - 1) >> 8, (block.Z * Edge - 1) >> 8,
                (block.X * Edge + Edge) >> 8, (block.Y * Edge + Edge) >> 8, (block.Z * Edge + Edge) >> 8, Dirty);
        }
        if (MicroChunks.Count > 0)
        {
            foreach ((Cell block, MicroPageData page) in source.Pages)
                if (!target.Pages.ContainsKey(block) &&
                    MicroChunks.TryGetValue(new Cell(block.X >> 4, block.Y >> 4, block.Z >> 4), out var list))
                    list.Add((block, page));
            foreach ((Cell block, MicroPageData? page) in target.Pages)
                if (page is { Count: > 0 })
                    MicroChunks[new Cell(block.X >> 4, block.Y >> 4, block.Z >> 4)].Add((block, page));
        }

        if (target.Regions is not { } regions) return;
        RegionsChanged = true;
        var before = new HashSet<MicroVoxelRegionDescriptor>(source.Regions, ReferenceEqualityComparer.Instance);
        var after = new HashSet<MicroVoxelRegionDescriptor>(regions, ReferenceEqualityComparer.Instance);
        foreach (MicroVoxelRegionDescriptor region in source.Regions.Concat(regions))
        {
            if (before.Contains(region) == after.Contains(region)) continue;
            token.ThrowIfCancellationRequested();
            MicroVoxelRegionBounds b = region.Bounds;
            double chunks = ((b.MaxX >> 8) - (double)(b.MinX >> 8) + 1) * ((b.MaxY >> 8) - (double)(b.MinY >> 8) + 1) *
                ((b.MaxZ >> 8) - (double)(b.MinZ >> 8) + 1);
            if (chunks > 8) { LargeRegionChanges.Add(b); continue; }
            for (int x = b.MinX >> 8; x <= b.MaxX >> 8; x++)
            for (int y = b.MinY >> 8; y <= b.MaxY >> 8; y++)
            for (int z = b.MinZ >> 8; z <= b.MaxZ >> 8; z++)
                Primary.Add(new Cell(x, y, z));
            // One microvoxel beyond the region reaches the neighbours that show its faces.
            AddDirty((b.MinX - 1) >> 8, (b.MinY - 1) >> 8, (b.MinZ - 1) >> 8,
                (b.MaxX + 1) >> 8, (b.MaxY + 1) >> 8, (b.MaxZ + 1) >> 8, Dirty);
        }
    }
}
