namespace VoxelForge.Native;

/// <summary>
/// Compares compiled bulk edits, their analysis and journal based undo against a plain
/// cell by cell model, on random worlds that cross column sections and negative space.
/// </summary>
[RegressionSuite]
internal static class BulkEditDiagnostics
{
    private const int Height = 300, Compact = 64;
    private static readonly EditWorld Bounds = new(Height, 1000);

    public static void RunAll()
    {
        VerifyRunListWrites();
        for (int seed = 1; seed <= 60; seed++) VerifyRandomEdit(seed);
        VerifyRegionJournal();
        VerifyNeighbourChunks();
        VerifyCollisionChunks();
        VerifyFillAndMakerRoom();
        for (int seed = 1; seed <= 20; seed++) VerifyWholeSections(seed);
    }

    /// <summary>Swapping a prepared section does what writing its columns one by one does.</summary>
    private static void VerifyWholeSections(int seed)
    {
        var random = new Random(seed);
        var one = new RleVoxelStorage();
        var whole = new RleVoxelStorage();
        var key = new ColumnKey(-1, 0, 2);
        (int X, int Z) At(int index) => (-32 + index % 32, 64 + index / 32);
        RleVoxelRun[]? RandomRuns() => random.Next(4) == 0 ? null
            : RleRuns.Write(null, random.Next(200), random.Next(1, 50), (ushort)random.Next(1, 4));
        for (int index = 0; index < 1024; index += random.Next(1, seed + 1))
        {
            RleVoxelRun[]? runs = RandomRuns();
            one.SetRuns(key, index, runs);
            whole.SetRuns(key, index, runs);
        }
        var changes = new Dictionary<int, RleVoxelRun[]?>();
        for (int i = 0; i < 700; i++)
        {
            int index = random.Next(1024);
            // Some keep what is there, so there is nothing to record for them.
            changes[index] = seed % 5 == 0 ? null : random.Next(5) == 0 ? one.GetRuns(key, index)?.ToArray() : RandomRuns();
        }

        var (probeX, probeZ) = At(changes.Keys.First());
        whole.GetSurfaceHeight(probeX, probeZ, 256);
        RleVoxelStorage copy = whole.Clone();
        Dictionary<int, RleVoxelRun[]> before = whole.CaptureColumn(key);
        var kept = new Dictionary<int, RleVoxelRun[]>(before);
        PreparedSection section = RleVoxelStorage.PrepareSection(before, changes);

        var oneJournal = new EditStep();
        var wholeJournal = new EditStep();
        one.Journal = oneJournal;
        whole.Journal = wholeJournal;
        foreach ((int index, RleVoxelRun[]? runs) in changes) one.SetRuns(key, index, runs);
        whole.AcknowledgeAllChanges();
        Check(whole.TrySwapSection(key, section), $"seed {seed}: the section swaps");
        Check(section.Reverse.Count == 0 || whole.CaptureDirtyChunkSnapshots(includeAll: false).Any(chunk =>
            new ColumnKey(chunk.X, chunk.Section, chunk.Z) == key), $"seed {seed}: a swapped section is saved");

        void Same(string when)
        {
            Check(one.StoredVoxelCount == whole.StoredVoxelCount, $"seed {seed} {when}: count {whole.StoredVoxelCount}, expected {one.StoredVoxelCount}");
            Check(one.EnumerateVoxels().ToHashSet().SetEquals(whole.EnumerateVoxels().ToHashSet()), $"seed {seed} {when}: voxels");
            Check(one.AllocatedChunkColumnCount == whole.AllocatedChunkColumnCount, $"seed {seed} {when}: sections");
            for (int index = 0; index < 1024; index++)
            {
                var (x, z) = At(index);
                Check(one.GetSurfaceHeight(x, z, 256) == whole.GetSurfaceHeight(x, z, 256), $"seed {seed} {when}: height {index}");
            }
        }
        Same("swapped");
        Check(oneJournal.Columns.Count == wholeJournal.Columns.Count && (oneJournal.Columns.Count == 0 ||
            oneJournal.Columns[key].Count == wholeJournal.Columns[key].Count &&
            oneJournal.Columns[key].All(pair => RleRuns.Same(pair.Value, wholeJournal.Columns[key][pair.Key]))),
            $"seed {seed}: same undo step");
        bool Untouched(Dictionary<int, RleVoxelRun[]> table) =>
            table.Count == kept.Count && table.All(pair => ReferenceEquals(kept[pair.Key], pair.Value));
        Check(Untouched(before), $"seed {seed}: the capture stays as it was");

        // Later writes go to the storage only, and a section that was written is not swapped.
        Dictionary<int, RleVoxelRun[]> later = whole.CaptureColumn(key);
        var laterKept = new Dictionary<int, RleVoxelRun[]>(later);
        PreparedSection stale = RleVoxelStorage.PrepareSection(later, new() { [1] = null, [2] = RleRuns.Write(null, 0, 9, 3) });
        var (lx, lz) = At(3);
        one.SetVoxelType(lx, 250, lz, 2);
        whole.SetVoxelType(lx, 250, lz, 2);
        one.SetVoxelSpan(lx + 1, lz, 240, 5, 2);
        whole.SetVoxelSpan(lx + 1, lz, 240, 5, 2);
        Same("written again");
        Check(later.Count == laterKept.Count && later.All(pair => ReferenceEquals(laterKept[pair.Key], pair.Value)),
            $"seed {seed}: writes leave a capture alone");
        Check(!whole.TrySwapSection(key, stale), $"seed {seed}: a stale section is refused");
        Same("after the refusal");

        copy.SetRuns(key, 0, RleRuns.Write(null, 0, 256, 3));
        Same("after writing the clone");

        // A copy of an undo step and the step it came from record on their own.
        int recorded = wholeJournal.ColumnCount;
        EditStep second = wholeJournal.Copy();
        int free = Enumerable.Range(0, 1024).First(i => !wholeJournal.Columns[key].ContainsKey(i));
        wholeJournal.RecordColumn(key, free, null);
        Check(wholeJournal.ColumnCount == recorded + 1 && second.ColumnCount == recorded, $"seed {seed}: the copy stays");
        second.RecordColumns(key, new() { [free] = RleRuns.Write(null, 0, 2, 1) });
        Check(wholeJournal.Columns[key][free] is null && second.Columns[key][free] is not null, $"seed {seed}: the step stays");
    }

    private static void VerifyRunListWrites()
    {
        var random = new Random(7);
        RleVoxelRun[]? runs = null;
        var model = new ushort[256];
        for (int step = 0; step < 4000; step++)
        {
            int start = random.Next(256), length = random.Next(1, Math.Min(40, 256 - start) + 1);
            ushort type = (ushort)random.Next(3);
            RleVoxelRun[]? next = RleRuns.Write(runs, start, length, type);
            bool differs = model.AsSpan(start, length).IndexOfAnyExcept(type) >= 0;
            Check(differs != ReferenceEquals(next, runs), "an unchanged write returns the same list");
            model.AsSpan(start, length).Fill(type);
            runs = next;
            for (int y = 0; y < 256; y++) Check(RleRuns.TypeAt(runs, y) == model[y], $"run list cell {y} after step {step}");
            Check((runs is null) == (model.AsSpan().IndexOfAnyExcept((ushort)0) < 0), "all air is null");
            if (runs is null) continue;
            Check(runs.Sum(run => run.RunLength) == 256 && runs.Zip(runs.Skip(1)).All(p => p.First.VoxelType != p.Second.VoxelType),
                "run list stays canonical");
        }
    }

    private sealed class World
    {
        public readonly RleVoxelStorage Blocks = new();
        public readonly Dictionary<Cell, MicroPageData> Pages = new();
        public readonly Dictionary<Cell, LightValue> Lights = new();
        public readonly MicroVoxelRegionStore Regions = new();
    }

    private sealed class Model
    {
        public readonly Dictionary<Cell, ushort> Blocks = new(), Micro = new();
        public readonly Dictionary<Cell, int> Lights = new();

        public void ClearMicro(Cell block)
        {
            foreach (Cell cell in Micro.Keys.Where(c => new Cell(c.X >> 4, c.Y >> 4, c.Z >> 4) == block).ToList())
                Micro.Remove(cell);
        }

        public void Write(int x, int y, int z, ushort material)
        {
            if (y < 0 || y >= Height) return;
            var cell = new Cell(x, y, z);
            if (Blocks.GetValueOrDefault(cell) == material) return;
            if (material == 0) Blocks.Remove(cell);
            else
            {
                Blocks[cell] = material;
                ClearMicro(cell);
            }
            Lights.Remove(cell);
        }
    }

    private static Cell RandomCell(Random random) =>
        new(random.Next(-9, 10), random.Next(250, 263), random.Next(-9, 10));

    private static (World, Model) RandomWorld(Random random)
    {
        var world = new World();
        var model = new Model();
        for (int i = random.Next(600); i > 0; i--)
        {
            Cell cell = RandomCell(random);
            ushort type = (ushort)random.Next(1, 4);
            world.Blocks.SetVoxelType(cell.X, cell.Y, cell.Z, type);
            model.Blocks[cell] = type;
            if (random.Next(6) != 0) continue;
            int range = random.Next(1, 16);
            world.Lights[cell] = new LightValue(true, range);
            model.Lights[cell] = range;
        }
        for (int i = random.Next(8); i > 0; i--)
        {
            Cell block = RandomCell(random);
            if (model.Blocks.ContainsKey(block)) continue;
            if (!world.Pages.TryGetValue(block, out MicroPageData? page)) world.Pages[block] = page = new MicroPageData();
            for (int j = random.Next(1, 40); j > 0; j--)
            {
                int index = random.Next(4096);
                page.Set(index, 2);
                model.Micro[MicroCellAt(block, index)] = 2;
            }
        }
        // A pattern region over a few empty blocks above the rest.
        if (random.Next(2) == 0)
        {
            var bounds = new MicroVoxelRegionBounds(-32, 264 * 16, -32, 15, 264 * 16 + 7, 15);
            world.Regions.AddUniform(bounds, 3);
            for (int x = bounds.MinX; x <= bounds.MaxX; x++)
            for (int y = bounds.MinY; y <= bounds.MaxY; y++)
            for (int z = bounds.MinZ; z <= bounds.MaxZ; z++)
                model.Micro[new Cell(x, y, z)] = 3;
        }
        return (world, model);
    }

    private static Cell MicroCellAt(Cell block, int index) =>
        new(block.X * 16 + (index & 15), block.Y * 16 + (index >> 8), block.Z * 16 + ((index >> 4) & 15));

    private static EditOps RandomOps(Random random, Model model)
    {
        var ops = new EditOps();
        if (random.Next(2) == 0)
        {
            Cell min = RandomCell(random) with { };
            var max = new Cell(min.X + random.Next(6), min.Y + random.Next(16), min.Z + random.Next(6));
            ops.Erase.Add((min, max));
            bool Inside(Cell c) => c.X >= min.X && c.X <= max.X && c.Y >= min.Y && c.Y <= max.Y && c.Z >= min.Z && c.Z <= max.Z;
            foreach (Cell cell in model.Blocks.Keys.Where(Inside).ToList()) model.Blocks.Remove(cell);
            foreach (Cell cell in model.Lights.Keys.Where(Inside).ToList()) model.Lights.Remove(cell);
            foreach (Cell cell in model.Micro.Keys.Where(c => Inside(new Cell(c.X >> 4, c.Y >> 4, c.Z >> 4))).ToList())
                model.Micro.Remove(cell);
        }
        if (random.Next(3) == 0)
        {
            Cell min = RandomCell(random);
            var max = new Cell(min.X + random.Next(8), min.Y + random.Next(20), min.Z + random.Next(8));
            ops.EraseMicro.Add((min, max));
            foreach (Cell cell in model.Micro.Keys.Where(c => c.X >> 4 >= min.X && c.X >> 4 <= max.X && c.Y >> 4 >= min.Y &&
                c.Y >> 4 <= max.Y && c.Z >> 4 >= min.Z && c.Z >> 4 <= max.Z).ToList())
                model.Micro.Remove(cell);
        }
        for (int i = random.Next(20); i > 0; i--)
        {
            Cell start = RandomCell(random);
            if (random.Next(10) == 0) start = start with { Y = 264 };
            int length = random.Next(1, 9);
            ushort material = (ushort)random.Next(4);
            ops.Runs.Add((start.X, start.Z, start.Y, length, material));
            for (int y = start.Y; y < start.Y + length; y++) model.Write(start.X, y, start.Z, material);
        }
        if (random.Next(3) != 0) AddClip(random, ops, model);
        return ops;
    }

    private static void AddClip(Random random, EditOps ops, Model model)
    {
        var size = new Cell(random.Next(1, 8), random.Next(1, 10), random.Next(1, 8));
        var blocks = new Dictionary<Cell, string>();
        var micro = new Dictionary<Cell, string>();
        var lights = new Dictionary<Cell, int>();
        string[] ids = ["", "a", "b", "c"];
        for (int i = random.Next(60); i > 0; i--)
        {
            var cell = new Cell(random.Next(size.X), random.Next(size.Y), random.Next(size.Z));
            blocks[cell] = ids[random.Next(1, 4)];
            if (random.Next(5) == 0) lights[cell] = random.Next(1, 16);
        }
        for (int i = random.Next(3); i > 0; i--)
        {
            var block = new Cell(random.Next(size.X), random.Next(size.Y), random.Next(size.Z));
            if (blocks.ContainsKey(block)) continue;
            // Some pages are full enough to become pattern regions.
            for (int j = random.Next(2) == 0 ? random.Next(1, 30) : random.Next(100, 200); j > 0; j--)
                micro[MicroCellAt(block, random.Next(4096))] = ids[random.Next(1, 4)];
        }
        VoxelClip clip = VoxelClip.Capture(new Cell(0, 0, 0), new Cell(size.X - 1, size.Y - 1, size.Z - 1),
            blocks.Select(p => (p.Key, p.Value)), micro.Select(p => (p.Key, p.Value)),
            lights.Select(p => (p.Key, p.Value)));
        Cell origin = RandomCell(random);
        var materials = clip.Palette.Select(id => (ushort)Math.Max(0, Array.IndexOf(ids, id))).ToArray();
        Cell At(Cell local) => new(origin.X + local.X, origin.Y + local.Y, origin.Z + local.Z);
        // Sometimes the player stands in a few of the cells: those stay as they are.
        HashSet<Cell>? skip = random.Next(2) == 0 ? null : blocks.Keys.Concat(micro.Keys.Select(BlockOf))
            .Where(_ => random.Next(4) == 0).Select(At).ToHashSet();
        ops.Clips.Add(new ClipStamp(clip, origin, materials, skip));
        if (skip is not null)
        {
            foreach (Cell local in blocks.Keys.Where(local => skip.Contains(At(local))).ToList()) { blocks.Remove(local); lights.Remove(local); }
            foreach (Cell cell in micro.Keys.Where(cell => skip.Contains(At(BlockOf(cell)))).ToList()) micro.Remove(cell);
        }

        foreach ((Cell local, string id) in blocks)
            model.Write(At(local).X, At(local).Y, At(local).Z, (ushort)Array.IndexOf(ids, id));
        foreach (var page in micro.GroupBy(p => new Cell(p.Key.X >> 4, p.Key.Y >> 4, p.Key.Z >> 4)))
        {
            Cell block = At(page.Key);
            if (block.Y >= Height) continue;
            model.Write(block.X, block.Y, block.Z, 0);
            model.ClearMicro(block);
            foreach ((Cell cell, string id) in page)
                model.Micro[new Cell(cell.X + origin.X * 16, cell.Y + origin.Y * 16, cell.Z + origin.Z * 16)] =
                    (ushort)Array.IndexOf(ids, id);
        }
        // Lights of written blocks end as the clip has them.
        foreach ((Cell local, _) in blocks)
        {
            Cell cell = At(local);
            if (lights.TryGetValue(local, out int range)) { if (model.Blocks.ContainsKey(cell)) model.Lights[cell] = range; }
            else model.Lights.Remove(cell);
        }
    }

    private static Cell BlockOf(Cell micro) => new(micro.X >> 4, micro.Y >> 4, micro.Z >> 4);

    private static EditSource Capture(World world, IEnumerable<ColumnKey> columns)
    {
        var source = new EditSource();
        foreach (ColumnKey key in columns) source.Columns.Add(key, world.Blocks.CaptureColumn(key));
        foreach ((Cell cell, MicroPageData page) in world.Pages) source.Pages.Add(cell, page);
        foreach ((Cell cell, LightValue light) in world.Lights) source.Lights.Add(cell, light);
        source.Regions = world.Regions.CaptureDescriptors().ToArray();
        source.RegionCells = world.Regions.OccupiedCount;
        return source;
    }

    // What the app's swap does, recording the replaced values into reverse.
    private static void Apply(World world, EditStep target, EditStep reverse)
    {
        world.Blocks.Journal = reverse;
        world.Regions.Journal = reverse;
        foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) in target.Columns)
            foreach ((int index, RleVoxelRun[]? runs) in column)
                world.Blocks.SetRuns(key, index, runs);
        foreach ((Cell cell, MicroPageData? page) in target.Pages)
        {
            reverse.RecordPage(cell, world.Pages.GetValueOrDefault(cell));
            if (page is null) world.Pages.Remove(cell);
            else world.Pages[cell] = page;
        }
        if (target.Regions is not null) world.Regions.Swap(target.Regions, target.RegionCells);
        foreach ((Cell cell, LightValue? light) in target.Lights)
        {
            reverse.RecordLight(cell, world.Lights.TryGetValue(cell, out LightValue old) ? old : null);
            if (light is { } value) world.Lights[cell] = value;
            else world.Lights.Remove(cell);
        }
        world.Blocks.Journal = null;
        world.Regions.Journal = null;
    }

    private static void Match(World world, Model model, string scenario)
    {
        var blocks = world.Blocks.EnumerateVoxels().ToDictionary(v => new Cell(v.X, v.Y, v.Z), v => v.VoxelType);
        Check(blocks.Count == model.Blocks.Count && world.Blocks.StoredVoxelCount == blocks.Count &&
            model.Blocks.All(p => blocks.GetValueOrDefault(p.Key) == p.Value), $"{scenario}: blocks");
        Check(world.Blocks.Validate(out string error), $"{scenario}: {error}");
        Check(world.Lights.Count == model.Lights.Count &&
            model.Lights.All(p => world.Lights.TryGetValue(p.Key, out LightValue l) && l.Range == p.Value), $"{scenario}: lights");

        long cells = world.Pages.Values.Sum(page => (long)page.Count) + world.Regions.OccupiedCount;
        Check(cells == model.Micro.Count, $"{scenario}: microvoxel count {cells}, expected {model.Micro.Count}");
        foreach ((Cell cell, ushort material) in model.Micro)
        {
            var block = new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4);
            int index = (((cell.Y & 15) << 4 | (cell.Z & 15)) << 4) | (cell.X & 15);
            ushort found = world.Pages.TryGetValue(block, out MicroPageData? page) && page.IsOccupied(index)
                ? page.Materials[index]
                : world.Regions.TryGetMaterial(cell.X, cell.Y, cell.Z, out ushort pattern) ? pattern : (ushort)0;
            Check(found == material, $"{scenario}: microvoxel {cell}");
        }
    }

    private static void VerifyRandomEdit(int seed)
    {
        var random = new Random(seed);
        (World world, Model model) = RandomWorld(random);
        var before = new Model();
        foreach (var p in model.Blocks) before.Blocks.Add(p.Key, p.Value);
        foreach (var p in model.Micro) before.Micro.Add(p.Key, p.Value);
        foreach (var p in model.Lights) before.Lights.Add(p.Key, p.Value);
        Match(world, before, $"seed {seed} start");

        long singleBefore = world.Pages.Values.Sum(page => (long)page.Count);
        EditOps ops = RandomOps(random, model);
        EditSource source = Capture(world, EditCompiler.Footprint(ops, Bounds));
        EditStep target = EditCompiler.Compile(source, ops, Bounds, Compact);
        EditAnalysis analysis = EditAnalysis.Analyze(source, target, Height, 7, new HashSet<ushort> { 2 });
        Match(world, before, $"seed {seed}: preparing leaves the world alone");

        var undo = new EditStep();
        world.Blocks.AcknowledgeAllChanges();
        Apply(world, target, undo);
        // Saving must see every swapped column, also one that is now empty.
        var dirty = world.Blocks.CaptureDirtyChunkSnapshots(includeAll: false)
            .Select(s => new ColumnKey(s.X, s.Section, s.Z)).ToHashSet();
        Check(dirty.SetEquals(target.Columns.Keys), $"seed {seed}: swapped columns are saved");
        Match(world, model, $"seed {seed} edit");

        long added = model.Blocks.Keys.LongCount(c => !before.Blocks.ContainsKey(c));
        long removed = before.Blocks.Keys.LongCount(c => !model.Blocks.ContainsKey(c));
        Check(analysis.BlocksAdded == added && analysis.BlocksRemoved == removed, $"seed {seed}: block counts");
        Check(analysis.SingleMicroDelta == world.Pages.Values.Sum(page => (long)page.Count) - singleBefore,
            $"seed {seed}: single microvoxel count");

        var changed = model.Blocks.Keys.Union(before.Blocks.Keys)
            .Where(c => model.Blocks.GetValueOrDefault(c) != before.Blocks.GetValueOrDefault(c)).ToList();
        foreach (Cell cell in changed)
        {
            var chunk = new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4);
            Check(analysis.Primary.Contains(chunk) && analysis.Spans.ContainsKey(chunk), $"seed {seed}: chunk of {cell}");
            if ((cell.X & 15) == 0) Check(analysis.Dirty.Contains(chunk with { X = chunk.X - 1 }), $"seed {seed}: neighbour -x");
            if ((cell.Y & 15) == 15) Check(analysis.Dirty.Contains(chunk with { Y = chunk.Y + 1 }), $"seed {seed}: neighbour +y");
        }
        foreach ((Cell chunk, List<RleVoxelSpan> spans) in analysis.Spans)
        {
            var listed = new Dictionary<Cell, ushort>();
            foreach (RleVoxelSpan span in spans)
                for (int y = span.StartY; y < span.StartY + span.Length; y++)
                    listed.Add(new Cell(span.X, y, span.Z), span.VoxelType);
            var expected = model.Blocks.Where(p => new Cell(p.Key.X >> 4, p.Key.Y >> 4, p.Key.Z >> 4) == chunk).ToList();
            Check(listed.Count == expected.Count && expected.All(p => listed.GetValueOrDefault(p.Key) == p.Value),
                $"seed {seed}: index of chunk {chunk}");
            ulong[] words = analysis.Collision[chunk];
            Check(words.Sum(w => System.Numerics.BitOperations.PopCount(w)) == expected.Count && expected.All(p =>
            {
                int i = (p.Key.Y & 15) << 8 | (p.Key.Z & 15) << 4 | (p.Key.X & 15);
                return (words[i >> 6] & (1UL << (i & 63))) != 0;
            }), $"seed {seed}: collision of chunk {chunk}");
        }

        // Undo, redo and undo again through the recorded steps.
        var redo = new EditStep();
        Apply(world, undo, redo);
        Match(world, before, $"seed {seed} undo");
        var again = new EditStep();
        Apply(world, redo, again);
        Match(world, model, $"seed {seed} redo");

        // Single writes made while a step is open belong to it.
        var open = new EditStep();
        world.Blocks.Journal = open;
        for (int i = 0; i < 40; i++)
        {
            Cell cell = RandomCell(random);
            if (i % 2 == 0) world.Blocks.SetVoxelType(cell.X, cell.Y, cell.Z, (ushort)random.Next(4));
            else world.Blocks.SetVoxelSpan(cell.X, cell.Z, cell.Y, random.Next(1, 12), (ushort)random.Next(4));
        }
        Apply(world, open.Copy(), new EditStep());
        Match(world, model, $"seed {seed} open step");
    }

    private static void VerifyRegionJournal()
    {
        var store = new MicroVoxelRegionStore();
        store.AddUniform(new MicroVoxelRegionBounds(0, 0, 0, 63, 63, 63), 1);
        MicroVoxelRegionDescriptor[] first = store.CaptureDescriptors().ToArray();
        long count = store.OccupiedCount;
        var step = new EditStep();
        store.Journal = step;
        store.RemoveOccupied(new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15));
        store.AddUniform(new MicroVoxelRegionBounds(1000, 0, 0, 1003, 3, 3), 2);
        Check(step.Regions is not null && step.Regions.SequenceEqual(first) && step.RegionCells == count,
            "the first region list of a step is kept");
        store.Journal = null;
        store.Swap(step.Regions!, step.RegionCells);
        Check(store.OccupiedCount == count && store.TryGetMaterial(5, 5, 5, out _) &&
            !store.TryGetMaterial(1001, 1, 1, out _), "regions restored");

        // Lookups through the bucket index agree with the list, also for large regions.
        var many = new MicroVoxelRegionStore();
        var random = new Random(3);
        var added = new List<MicroVoxelRegionBounds>();
        for (int i = 0; i < 200; i++)
        {
            int x = i * 40 - 4000, size = i % 50 == 0 ? 900 : 7;
            var bounds = new MicroVoxelRegionBounds(x, i % 50 == 0 ? 5000 + i * 20 : 0, -20, x + size, (i % 50 == 0 ? 5000 + i * 20 : 0) + 7, -13);
            many.AddUniform(bounds, 4);
            added.Add(bounds);
        }
        for (int i = 0; i < 2000; i++)
        {
            MicroVoxelRegionBounds b = added[random.Next(added.Count)];
            int x = random.Next(b.MinX - 4, b.MaxX + 5), y = random.Next(b.MinY - 2, b.MaxY + 3), z = random.Next(-24, -8);
            bool expected = added.Any(r => x >= r.MinX && x <= r.MaxX && y >= r.MinY && y <= r.MaxY && z >= r.MinZ && z <= r.MaxZ);
            Check(many.TryGetMaterial(x, y, z, out _) == expected, $"indexed lookup at {x} {y} {z}");
        }
    }

    // A block on a chunk face shows in the meshes (and their shading) next to it.
    private static void VerifyNeighbourChunks()
    {
        foreach ((int local, int step) in new[] { (0, -1), (15, 1) })
        {
            var ops = new EditOps();
            ops.Runs.Add((32 + local, 48 + local, 64 + local, 1, 1));
            EditSource source = Capture(new World(), EditCompiler.Footprint(ops, Bounds));
            EditAnalysis analysis = EditAnalysis.Analyze(source, EditCompiler.Compile(source, ops, Bounds, Compact),
                Height, 7, new HashSet<ushort>());
            var chunk = new Cell(2, 4, 3);
            Check(analysis.Primary.SetEquals([chunk]), "one chunk changed");
            foreach (Cell neighbour in new[] { chunk with { X = 2 + step }, chunk with { Y = 4 + step },
                chunk with { Z = 3 + step }, new Cell(2 + step, 4 + step, 3 + step) })
                Check(analysis.Dirty.Contains(neighbour), $"neighbour {neighbour} of a face cell");
            Check(!analysis.Dirty.Contains(chunk with { X = 2 - step }), "nothing on the far side");
        }
    }

    private static void VerifyCollisionChunks()
    {
        var map = new CollisionOccupancyMap();
        map.SetOccupied(new Cell(1, 1, 1));
        var words = new ulong[64];
        words[0] = 1UL << 3;
        map.SetChunk(new Cell(0, 0, 0), words);
        Check(map.IsOccupied(new Cell(3, 0, 0)) && !map.IsOccupied(new Cell(1, 1, 1)), "a chunk is replaced whole");
        words[0] = 0;
        Check(map.IsOccupied(new Cell(3, 0, 0)), "the map keeps its own copy");
        map.SetChunk(new Cell(0, 0, 0), null);
        Check(!map.IsOccupied(new Cell(3, 0, 0)), "an empty chunk is removed");
    }

    // Fill writes runs over a box without small blocks; the 3D Maker room starts at zero.
    private static void VerifyFillAndMakerRoom()
    {
        var world = new World();
        var lit = new Cell(2, 10, 2);
        world.Blocks.SetVoxelType(lit.X, lit.Y, lit.Z, 1);
        world.Lights[lit] = new LightValue(true, 9);
        var page = new MicroPageData();
        page.Set(5, 2);
        world.Pages[new Cell(3, 10, 2)] = page;
        var fill = new EditOps();
        fill.EraseMicro.Add((new Cell(2, 10, 2), new Cell(3, 10, 2)));
        fill.Runs.Add((2, 2, 10, 1, 1));
        fill.Runs.Add((3, 2, 10, 1, 1));
        EditStep target = EditCompiler.Compile(Capture(world, EditCompiler.Footprint(fill, Bounds)), fill, Bounds, Compact);
        Check(target.Lights.Count == 0, "a block that stays as it is keeps its light");
        Check(target.Pages.Count == 1 && target.Pages[new Cell(3, 10, 2)] is null, "small blocks of the box go");

        // The player's cells keep their small blocks, in pages and in regions.
        var stood = new World();
        var feet = new Cell(1, 4, 1);
        var other = new Cell(-1, 4, 1);
        var half = new MicroPageData();
        half.Set(5, 2);
        stood.Pages[feet] = half;
        stood.Pages[other] = half;
        stood.Regions.AddUniform(new MicroVoxelRegionBounds(-48, 80, -48, 63, 95, 63), 3);
        var head = new Cell(1, 5, 1);
        var around = new EditOps();
        around.EraseMicro.Add((new Cell(-3, 4, -3), new Cell(3, 5, 3)));
        around.Keep.UnionWith([feet, head]);
        EditStep kept = EditCompiler.Compile(Capture(stood, EditCompiler.Footprint(around, Bounds)), around, Bounds, Compact);
        Check(kept.Pages.Count == 1 && kept.Pages[other] is null, "the page under the feet stays");
        Apply(stood, kept, new EditStep());
        Check(stood.Regions.OccupiedCount == 4096, $"the region keeps the player's cell only, got {stood.Regions.OccupiedCount}");
        Check(stood.Regions.TryGetMaterial(16, 80, 16, out _) && stood.Regions.TryGetMaterial(31, 95, 31, out _), "in that cell");

        List<(Cell Min, Cell Max)> pieces = EditPlanning.Without(new Cell(0, 0, 0), new Cell(4, 4, 4), [new Cell(2, 2, 2), new Cell(2, 3, 2), new Cell(9, 9, 9)]);
        var covered = new List<Cell>();
        foreach ((Cell min, Cell max) in pieces)
            for (int x = min.X; x <= max.X; x++)
            for (int y = min.Y; y <= max.Y; y++)
            for (int z = min.Z; z <= max.Z; z++)
                covered.Add(new Cell(x, y, z));
        Check(covered.Count == 123 && covered.Distinct().Count() == 123 && !covered.Contains(new Cell(2, 3, 2)),
            $"box without cells covers each other cell once, got {covered.Count}");

        var room = new EditWorld(16, 15, Lowest: 0);
        var outside = new EditOps();
        for (int x = -2; x <= 17; x++) outside.Runs.Add((x, x, 14, 4, 1));
        EditStep inRoom = EditCompiler.Compile(Capture(new World(), EditCompiler.Footprint(outside, room)), outside, room, Compact);
        var made = new World();
        Apply(made, inRoom, new EditStep());
        var cells = made.Blocks.EnumerateVoxels().ToList();
        Check(cells.Count == 32 && cells.All(v => v.X is >= 0 and <= 15 && v.Z is >= 0 and <= 15 && v.Y is >= 14 and <= 15),
            $"nothing leaves the maker room, got {cells.Count}");

        // Clearing a huge box costs what is in it, and takes all of it.
        var sparse = new World();
        foreach (Cell cell in new[] { new Cell(-900, 0, -900), new Cell(0, 299, 0), new Cell(900, 255, 900), new Cell(900, 256, 901) })
            sparse.Blocks.SetVoxelType(cell.X, cell.Y, cell.Z, 3);
        var clear = new EditOps();
        clear.Erase.Add((new Cell(-1000, 0, -1000), new Cell(1000, 299, 1000)));
        EditSource source = Capture(sparse, EditCompiler.Footprint(clear, Bounds));
        var time = System.Diagnostics.Stopwatch.StartNew();
        EditStep cleared = EditCompiler.Compile(source, clear, Bounds, Compact);
        Check(time.Elapsed.TotalSeconds < 0.5, $"clearing a sparse box took {time.Elapsed.TotalSeconds:F2} s");
        Apply(sparse, cleared, new EditStep());
        Check(sparse.Blocks.StoredVoxelCount == 0, "a huge clear takes every block");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }
}
