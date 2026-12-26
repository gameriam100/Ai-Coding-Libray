using System.Text;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class DataSafetyDiagnostics
{
    public static void RunAll()
    {
        LimitsAndClamp();
        PagesBecomeRegionsWithoutLoss();
        ArchiveAtTheLimit();
        ArchiveBringsItsCustomBlocks();
        ClipKeepsLightsAndDefinitions();
        HistoryBudget();
        BackupCopiesEverySave();
        DeletedMaterialLeavesRegions();
    }

    private static void DeletedMaterialLeavesRegions()
    {
        var cells = new List<(Cell, ushort)>();
        for (int i = 0; i < 200; i++) cells.Add((new Cell(i % 16, i / 16, 0), (ushort)(i < 120 ? 1 : 2)));
        var regions = MicroPageCompactor.Split(cells).Pages;
        regions.Add(MicroVoxelRegionDescriptor.Uniform(new MicroVoxelRegionBounds(32, 0, 0, 47, 15, 15), 2));
        regions.Add(MicroVoxelRegionDescriptor.Uniform(new MicroVoxelRegionBounds(64, 0, 0, 79, 15, 15), 3));
        var changed = new List<MicroVoxelRegionBounds>();
        var store = new MicroVoxelRegionStore();
        store.ReplaceAll(MicroPageCompactor.Without(regions, new HashSet<ushort> { 2 }, changed));
        Check(store.OccupiedCount == 120 + 4096 && changed.Count == 2, $"material removed: {store.OccupiedCount}");
    }

    private static void LimitsAndClamp()
    {
        Check(WorldLimits.Fits(10, 5, 0, 15) && !WorldLimits.Fits(10, 6, 0, 15), "additions stop at the limit");
        Check(WorldLimits.Fits(20, 3, 3, 15), "a move stays possible in an over-full world");
        Check(WorldLimits.TryClampOrigin(new Cell(5, -5, 7), 3, 10, 3, 300, 100, out Cell low) && low == new Cell(5, 0, 7), "floor");
        Check(WorldLimits.TryClampOrigin(new Cell(99, 298, -200), 3, 10, 3, 300, 100, out Cell high) &&
            high == new Cell(98, 290, -100), "ceiling and edges");
        Check(!WorldLimits.TryClampOrigin(default, 1, 301, 1, 300, 100, out _), "taller than the world");
    }

    private static void PagesBecomeRegionsWithoutLoss()
    {
        // An 80x80x80 volume is 512,000 cells, more than single cells may be saved as.
        var cells = new List<(Cell, ushort)>();
        for (int x = -16; x < 64; x++)
        for (int y = 0; y < 80; y++)
        for (int z = 0; z < 80; z++) cells.Add((new Cell(x, y, z), (ushort)(1 + ((x + 2 * y + 3 * z) & 3))));
        cells.Add((new Cell(200, 3, -40), 3));
        var (pages, single) = MicroPageCompactor.Split(cells);
        Check(pages.Count == 125 && single.Count == 1, $"pages {pages.Count}, single {single.Count}");

        var records = MicroVoxelRegionPersistenceCodec.Capture(pages, id => "b" + id);
        using var stream = new MemoryStream();
        MicroVoxelRegionPersistenceBinaryCodec.WriteSidecar(stream, records);
        stream.Position = 0;
        var restored = MicroVoxelRegionPersistenceCodec.Restore(
            MicroVoxelRegionPersistenceBinaryCodec.ReadSidecar(stream), id => ushort.Parse(id[1..]));
        var store = new MicroVoxelRegionStore();
        store.ReplaceAll(restored);
        Check(store.OccupiedCount == 512_000, $"restored {store.OccupiedCount}");
        foreach ((Cell cell, ushort material) in cells)
        {
            if (cell.X == 200) continue;
            if (!store.TryGetMaterial(cell.X, cell.Y, cell.Z, out ushort found) || found != material)
                throw new InvalidOperationException($"Microvoxel {cell} changed.");
        }
        Check(!store.TryGetMaterial(64, 0, 0, out _), "nothing added");
    }

    private static void ArchiveAtTheLimit()
    {
        // One run per block, the worst case, at the edit limit.
        var runs = new List<BinaryProjectRun>(WorldLimits.MaxBlocks);
        for (int i = 0; i < WorldLimits.MaxBlocks; i++)
            runs.Add(new BinaryProjectRun(i % 2000, i / 2000, i & 1, 1, 0));
        using var stream = new MemoryStream();
        BinaryProjectArchiveCodec.Write(stream, new BinaryProjectArchive("{}"u8.ToArray(), ["stone"], runs));
        stream.Position = 0;
        var read = BinaryProjectArchiveCodec.Read(stream, 1_000_000, 300, (string _) => true);
        Check(read.Runs.Count == WorldLimits.MaxBlocks && read.Runs[^1] == runs[^1], "4M blocks round trip");
    }

    private static void ArchiveBringsItsCustomBlocks()
    {
        byte[] metadata = Encoding.UTF8.GetBytes("""{"customTextureBlocks":[{"id":"custom_texture_a"}],"CustomColorBlocks":[{"Id":"custom_color_b"}]}""");
        using var stream = new MemoryStream();
        BinaryProjectArchiveCodec.Write(stream, new BinaryProjectArchive(metadata, ["custom_texture_a", "custom_color_b"],
            [new BinaryProjectRun(0, 0, 0, 1, 0)]));
        stream.Position = 0;
        var read = BinaryProjectArchiveCodec.Read(stream, 100, 300,
            (byte[] data) => BinaryProjectArchiveCodec.DefinedBlockIds(data).Contains);
        Check(read.Palette.Count == 2, "a fresh session opens its custom blocks");
        stream.Position = 0;
        Throws<InvalidDataException>(() => BinaryProjectArchiveCodec.Read(stream, 100, 300, (string _) => false), "unknown id");
    }

    private static void ClipKeepsLightsAndDefinitions()
    {
        var clip = VoxelClip.Capture(new Cell(0, 0, 0), new Cell(2, 1, 0),
            [(new Cell(0, 0, 0), "stone"), (new Cell(2, 1, 0), "glass")],
            lights: [(new Cell(2, 1, 0), 9), (new Cell(1, 0, 0), 4)]);
        clip.Definitions = [System.Text.Json.JsonSerializer.SerializeToElement(new { Id = "custom_texture_a" })];
        Check(clip.Lights().Single() == (new Cell(2, 1, 0), 9), "only lit blocks");
        VoxelClip turned = clip.RotateY(1, (id, _, _) => id);
        Check(turned.Lights().Single() == (new Cell(0, 1, 2), 9), "light turns with its block");
        Check(turned.FlipY((id, _, _) => id).Lights().Single() == (new Cell(0, 0, 2), 9), "light flips");
        VoxelClip loaded = VoxelClip.FromJson(turned.ToJson());
        Check(loaded.Lights().Single() == (new Cell(0, 1, 2), 9), "light saved");
        Check(loaded.Definitions?.Single().GetProperty("Id").GetString() == "custom_texture_a", "definitions saved");
    }

    private static void HistoryBudget()
    {
        var history = new BoundedEditHistory<int>(40);
        history.SetBudget(100, cost => cost);
        for (int i = 0; i < 6; i++) history.PushUndo(30);
        Check(history.UndoCount == 3, $"oldest steps dropped: {history.UndoCount}");
        history.PushUndo(500);
        Check(history.UndoCount == 1 && history.TryUndo(1, out int newest) && newest == 500, "the newest stays");
        int generation = history.Generation;
        history.Clear();
        Check(history.Generation != generation, "clear is visible");
    }

    private static void BackupCopiesEverySave()
    {
        string folder = Directory.CreateTempSubdirectory("vf-backup").FullName;
        try
        {
            Check(WorldBackup.Copy(folder) is null, "nothing to back up");
            Directory.CreateDirectory(Path.Combine(folder, "AutosaveChunks"));
            File.WriteAllText(Path.Combine(folder, "autosave.manifest.json"), "broken");
            File.WriteAllText(Path.Combine(folder, "world.vxf"), "old");
            File.WriteAllText(Path.Combine(folder, "AutosaveChunks", "a.json"), "chunk");
            string first = WorldBackup.Copy(folder)!;
            File.Delete(Path.Combine(folder, "AutosaveChunks", "a.json"));
            File.WriteAllText(Path.Combine(folder, "autosave.manifest.json"), "new");
            string second = WorldBackup.Copy(folder)!;
            Check(first != second && File.ReadAllText(Path.Combine(first, "autosave.manifest.json")) == "broken" &&
                File.ReadAllText(Path.Combine(first, "AutosaveChunks", "a.json")) == "chunk" &&
                File.ReadAllText(Path.Combine(first, "world.vxf")) == "old", "backup keeps the old files");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void Throws<T>(Action action, string what) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Data safety: expected {typeof(T).Name} for {what}.");
    }

    private static void Check(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException($"Data safety: {what}.");
    }
}
