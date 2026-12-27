namespace VoxelForge.Native;

[RegressionSuite]
internal static class VoxelClipDiagnostics
{
    public static void RunAll()
    {
        RotationTurnsBlocksMicrovoxelsAndIds();
        FlipAndMirror();
        JsonRoundTripAndOldFiles();
        LimitsAndBadInput();
        RepeatedSectionsAreStoredOnce();
    }

    private static void RepeatedSectionsAreStoredOnce()
    {
        // 4 x 2 x 3 copies of one 16^3 pattern with a hole and one odd section, plus
        // the same microvoxel page in three blocks.
        var blocks = new List<(Cell, string)>();
        for (int x = 0; x < 64; x++)
        for (int y = 0; y < 40; y++)
        for (int z = 0; z < 48; z++)
            if (((x & 15) + (y & 15) * 3 + (z & 15) * 5) % 7 != 0 && !(x < 16 && y < 16 && z < 16 && x == z))
                blocks.Add((new Cell(x, y, z), ((x ^ y ^ z) & 16) == 0 ? "stone" : "dirt"));
        var micro = new List<(Cell, string)>();
        foreach (int block in new[] { 1, 2, 3 })
            for (int i = 0; i < 9; i++) micro.Add((new Cell(block * 16 + i, 45 * 16, i), "glass"));
        VoxelClip clip = VoxelClip.Capture(new Cell(0, 0, 0), new Cell(63, 47, 47), blocks, micro,
            [(new Cell(20, 3, 4), 9)]);
        (int unique, int used) = clip.SectionUse;
        Check(used > 20 && unique < used / 2, $"equal sections are shared ({unique} of {used})");
        Equal(blocks.Count, clip.BlockCount, "block count with shared sections");
        Equal(micro.Count, clip.MicroCount, "microvoxel count with shared pages");
        var expected = blocks.ToDictionary(b => b.Item1, b => b.Item2);
        Check(clip.Blocks().Count() == expected.Count && clip.Blocks().All(b => expected[b.Cell] == b.Id), "blocks read back");

        string json = clip.ToJson();
        Check(json.Contains("\"Version\":3"), "a repeating clip is written as version 3");
        VoxelClip loaded = VoxelClip.FromJson(json);
        Same(clip, loaded, "version 3 round trip");
        Check(loaded.Lights().Single() == (new Cell(20, 3, 4), 9), "lights in version 3");
        Equal(clip.SectionUse.Unique, loaded.SectionUse.Unique, "sharing survives loading");
        Check(json.Length < 100_000, $"version 3 is small ({json.Length})");
        Throws<InvalidDataException>(() => VoxelClip.FromJson(json.Replace("\"Map\":[1", "\"Map\":[99999")), "bad section number");

        VoxelClip turned = clip.RotateY(1, (id, _, _) => id);
        VoxelClip back = turned.RotateY(3, (id, _, _) => id);
        Same(clip, back, "rotating shared sections");
        Check(Sample().ToJson().Contains("\"Version\":2"), "other clips stay version 2");
    }

    // Stand-in for block orientation: records the transform in the id.
    private static string Orient(string id, int turns, bool flip) => id + (turns != 0 ? $"@r{turns}" : "") + (flip ? "@f" : "");

    private static VoxelClip Sample() => VoxelClip.Capture(
        new Cell(12, 6, 23), new Cell(10, 5, 20),
        [(new Cell(10, 5, 20), "stone"), (new Cell(12, 6, 21), "dirt"), (new Cell(99, 5, 20), "outside")],
        [(new Cell(11 * 16 + 1, 5 * 16 + 2, 20 * 16 + 3), "glass")]);

    private static void RotationTurnsBlocksMicrovoxelsAndIds()
    {
        VoxelClip clip = Sample();
        Check(clip is { SizeX: 3, SizeY: 2, SizeZ: 4, BlockCount: 2, MicroCount: 1 }, "captured size and counts");
        Equal("stone@0", clip.Get(0, 0, 0) + "@0", "captured block");

        VoxelClip turned = clip.RotateY(1, Orient);
        Check(turned is { SizeX: 4, SizeZ: 3 }, "quarter turn swaps the horizontal size");
        // (x, z) -> (depth - 1 - z, x): the -Z/-X corner goes to the +X/-Z corner.
        Equal("stone@r1", turned.Get(3, 0, 0), "rotated corner");
        Equal("dirt@r1", turned.Get(2, 1, 2), "rotated block");
        // Block (1,0,0) voxel (1,2,3) -> block (3,0,1) voxel (15-3,2,1).
        Equal((new Cell(3 * 16 + 12, 2, 16 + 1), "glass@r1"), turned.MicroVoxels().Single(), "rotated microvoxel");

        VoxelClip full = clip.RotateY(1, (id, _, _) => id).RotateY(3, (id, _, _) => id);
        Same(clip, full, "rotate then rotate back");
        VoxelClip twice = clip.RotateY(2, (id, _, _) => id);
        Same(twice, clip.RotateY(1, (id, _, _) => id).RotateY(1, (id, _, _) => id), "two quarter turns");
        Check(ReferenceEquals(clip, clip.RotateY(4, Orient)), "full turn is a no-op");
    }

    private static void FlipAndMirror()
    {
        VoxelClip clip = Sample();
        VoxelClip flipped = clip.FlipY(Orient);
        Equal("stone@f", flipped.Get(0, 1, 0), "flipped block");
        Equal((new Cell(16 + 1, 16 + 13, 3), "glass@f"), flipped.MicroVoxels().Single(), "flipped microvoxel");

        // A shape that faces +X: its mirror across X is a half turn, across Z it is itself.
        var ramp = new ushort[4096];
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
        for (int x = y; x < 16; x++)
            ramp[x + 16 * (z + 16 * y)] = 1;
        // Chiral: a single off-axis column has no rotation equal to its X mirror.
        var chiral = (ushort[])ramp.Clone();
        for (int y = 0; y < 16; y++) chiral[0 + 16 * (3 + 16 * y)] = 2;

        VoxelClip alongX = clip.Mirror(ClipMirrorAxis.X, Orient, id => id == "stone" ? ramp : null, out int unmatched);
        Equal(0, unmatched, "matched shapes");
        Equal("stone@r2", alongX.Get(2, 0, 0), "mirrored ramp facing +X turns around");
        Equal("dirt", alongX.Get(0, 1, 1), "mirrored cube keeps its id");
        Equal((new Cell(16 + 14, 2, 3), "glass"), alongX.MicroVoxels().Single(), "mirrored microvoxel x");

        VoxelClip alongZ = clip.Mirror(ClipMirrorAxis.Z, Orient, id => id == "stone" ? ramp : null, out _);
        Equal("stone", alongZ.Get(0, 0, 3), "ramp is symmetric across Z");
        Equal((new Cell(16 + 1, 2, 3 * 16 + 12), "glass"), alongZ.MicroVoxels().Single(), "mirrored microvoxel z");

        clip.Mirror(ClipMirrorAxis.X, Orient, id => id == "stone" ? chiral : null, out unmatched);
        Equal(1, unmatched, "chiral shape is reported");
    }

    private static void JsonRoundTripAndOldFiles()
    {
        VoxelClip clip = Sample();
        clip.Name = "House";
        VoxelClip loaded = VoxelClip.FromJson(clip.ToJson());
        Same(clip, loaded, "version 2 round trip");
        Check(loaded.Name == "House" && loaded.Id == clip.Id && loaded.SavedAt == clip.SavedAt, "metadata round trip");

        // Run order is y + sizeY * (z + sizeZ * x), as the current library writes it.
        VoxelClip runs = VoxelClip.FromJson(
            """{"Id":"abcdefgh","Name":"Old","Size":[2,2,3],"Palette":["","stone"],"Runs":[{"PaletteIndex":0,"Length":7},{"PaletteIndex":1,"Length":1},{"PaletteIndex":0,"Length":4}],"BlockCount":1}""");
        Equal("stone", runs.Get(1, 1, 0), "run file position");
        Equal(1, runs.BlockCount, "run file count");

        // The oldest layout is a flat list in (y * sizeZ + z) * sizeX + x order.
        VoxelClip flat = VoxelClip.FromJson(
            """{"Name":"Older","Size":[2,2,3],"Blocks":[null,null,null,null,null,null,null,"dirt",null,null,null,null]}""");
        Equal("dirt", flat.Get(1, 1, 0), "block list position");
        Equal(1, flat.BlockCount, "block list count");
    }

    private static void LimitsAndBadInput()
    {
        Throws<ArgumentException>(() => VoxelClip.Capture(new Cell(0, 0, 0), new Cell(299, 299, 299), []), "cell cap");
        Throws<ArgumentException>(() => VoxelClip.Capture(new Cell(int.MinValue, 0, 0), new Cell(int.MaxValue, 0, 0), []), "edge cap");
        foreach (string json in new[]
        {
            "nonsense",
            """{"Size":[5000,5000,5000],"Palette":[""],"Runs":[]}""",
            """{"Size":[2,1,1],"Palette":["","a"],"Runs":[{"PaletteIndex":1,"Length":3}]}""",
            """{"Size":[2,1,1],"Palette":["","a"],"Runs":[{"PaletteIndex":2,"Length":2}]}""",
            """{"Size":[1,1,1],"Palette":[""],"Runs":[{"PaletteIndex":0,"Length":1}],"Micro":[{"X":0,"Y":0,"Z":0,"Data":"AAAA"}]}""",
        })
            Throws<InvalidDataException>(() => VoxelClip.FromJson(json), json);
    }

    private static void Same(VoxelClip a, VoxelClip b, string scenario) => Check(
        a.SizeX == b.SizeX && a.SizeY == b.SizeY && a.SizeZ == b.SizeZ &&
        a.Blocks().SequenceEqual(b.Blocks()) &&
        a.MicroVoxels().OrderBy(v => v.ToString()).SequenceEqual(b.MicroVoxels().OrderBy(v => v.ToString())), scenario);

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }

    private static void Equal<T>(T expected, T actual, string scenario) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{scenario}: expected {expected}, got {actual}.");

    private static void Throws<TException>(Action action, string scenario) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"{scenario}: expected {typeof(TException).Name}.");
    }
}
