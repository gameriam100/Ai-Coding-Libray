namespace VoxelForge.Native;

[RegressionSuite]
internal static class StructureStoreDiagnostics
{
    public static void RunAll()
    {
        KeepsEveryFile();
        ReadsOldFilesAndRemovesByMoving();
        Planning();
        OrientedClipMatchesGeometry();
    }

    private static void KeepsEveryFile()
    {
        string folder = Directory.CreateTempSubdirectory("vf-structures").FullName;
        try
        {
            VoxelClip clip = VoxelClip.Capture(new Cell(0, 0, 0), new Cell(1, 0, 0), [(new Cell(1, 0, 0), "stone")]);
            clip.Name = "a/b:c";
            for (int i = 0; i < 60; i++) StructureStore.Save(folder, clip);
            Require(StructureStore.List(folder).Count == 60 && Directory.GetFiles(folder).Length == 60,
                "every saved structure is listed and kept, even with one id");
            StructureInfo info = StructureStore.List(folder)[0];
            Require(info.BlockCount == 1 && info.SizeX == 2 && info.Name == "a/b:c", "header");
            Require(StructureStore.Load(info.FilePath).Get(1, 0, 0) == "stone", "load");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void ReadsOldFilesAndRemovesByMoving()
    {
        string folder = Directory.CreateTempSubdirectory("vf-structures").FullName;
        try
        {
            string runs = Path.Combine(folder, "runs.json"), flat = Path.Combine(folder, "flat.json");
            const string runsJson = """{"Id":"abcdefgh12","Name":"Runs","Size":[1,2,1],"Palette":["","dirt"],"Runs":[{"PaletteIndex":1,"Length":2}],"BlockCount":2,"SavedAt":"2025-01-02T00:00:00Z"}""";
            File.WriteAllText(runs, runsJson);
            File.WriteAllText(flat, """{"Name":"Flat","Size":[2,1,1],"Blocks":["stone",null]}""");
            File.WriteAllText(Path.Combine(folder, "broken.json"), "{");
            List<StructureInfo> listed = StructureStore.List(folder);
            Require(listed.Count == 2 && listed[0].Name == "Runs", "both old layouts listed, broken one skipped");
            Require(StructureStore.Load(runs).BlockCount == 2 && StructureStore.Load(flat).Get(0, 0, 0) == "stone", "old files load");
            Require(File.ReadAllText(runs) == runsJson && File.Exists(Path.Combine(folder, "broken.json")), "reading changes nothing");
            string moved = StructureStore.Remove(runs);
            Require(!File.Exists(runs) && File.ReadAllText(moved) == runsJson && StructureStore.List(folder).Count == 1, "remove keeps the file");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void Planning()
    {
        List<BlockRun> runs = EditPlanning.Runs(
        [
            new(new Cell(0, 1, 0), "a"), new(new Cell(0, 0, 0), "a"), new(new Cell(0, 2, 0), ""),
            new(new Cell(0, 2, 0), "a"), new(new Cell(1, 0, 0), "a"), new(new Cell(0, 4, 0), "a")
        ]);
        Require(runs.SequenceEqual([new(0, 0, 0, 3, "a"), new(0, 0, 4, 1, "a"), new BlockRun(1, 0, 0, 1, "a")]),
            "runs join, later edits win");
        var target = new Cell(10, 5, 10);
        Require(EditPlanning.PlacementOrigin(target, new Cell(0, 1, 0), 3, 4, 5) == new Cell(9, 5, 8), "on top");
        Require(EditPlanning.PlacementOrigin(target, new Cell(-1, 0, 0), 3, 4, 5) == new Cell(8, 5, 8), "west face");
        Require(EditPlanning.PlacementOrigin(target, new Cell(0, -1, 0), 3, 4, 5) == new Cell(9, 2, 8), "below");
        Require(EditPlanning.OrientId("s@r3", 1, false) == "s" && EditPlanning.OrientId("s", 1, true) == "s@r1f" &&
                EditPlanning.OrientId("s@r1f", 0, true) == "s@r1", "variant ids compose");
        Require(EditPlanning.Pattern(new Cell(0, 0, 0), new Cell(2, 2, 2), "Shell").Count() == 26, "shell");
        Require(EditPlanning.Pattern(new Cell(0, 0, 0), new Cell(2, 2, 2), "Pillars").Count() == 12, "pillars");
    }

    // Turning a clip with variant ids must equal turning the voxels those variants show.
    private static void OrientedClipMatchesGeometry()
    {
        var shape = new bool[4096];
        for (int y = 0; y < 3; y++) for (int z = 0; z < 5; z++) for (int x = 0; x < 9; x++) shape[x + 16 * (z + 16 * y)] = true;
        VoxelClip clip = VoxelClip.Capture(new Cell(0, 0, 0), new Cell(1, 0, 0), [(new Cell(1, 0, 0), "s@r1")]);
        VoxelClip turned = clip.RotateY(1, EditPlanning.OrientId);
        Require(turned.Get(0, 0, 1) == "s@r2", "block moved and variant turned");
        VoxelClip micro = VoxelClip.Capture(new Cell(0, 0, 0), new Cell(0, 0, 0), [], Voxels(shape));
        VoxelClip turnedMicro = micro.RotateY(1, EditPlanning.OrientId);
        var expected = Voxels(new BlockOrientation(1, false).Apply(shape)).Select(v => v.Cell).ToHashSet();
        Require(expected.SetEquals(turnedMicro.MicroVoxels().Select(v => v.Cell)), "clip and variant turn the same way");
    }

    private static IEnumerable<(Cell Cell, string Id)> Voxels(bool[] shape)
    {
        for (int i = 0; i < 4096; i++)
            if (shape[i]) yield return (new Cell(i & 15, i >> 8, (i >> 4) & 15), "m");
    }

    private static void Require(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException($"Structure store: {name}");
    }
}
