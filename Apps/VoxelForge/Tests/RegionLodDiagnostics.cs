namespace VoxelForge.Native;

[RegressionSuite]
internal static class RegionLodDiagnostics
{
    public static void RunAll()
    {
        VerifySwitchDistance();
        VerifyHysteresis();
        VerifyDropRadius();
        VerifyGpuCap();
        VerifyFarContent();
        VerifyInsideCube();
        VerifyFarPicture();
        Console.WriteLine("Region LOD diagnostics passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void VerifySwitchDistance()
    {
        const double fov = Math.PI / 3;
        Require(Math.Abs(RegionLod.SwitchDistance(1888, fov, 1) - 102.2f) < 0.2f, "16 pixel blocks.");
        Require(RegionLod.SwitchDistance(320, fov, 1) == 48f, "Lower clamp.");
        Require(RegionLod.SwitchDistance(8000, fov, 1) == 160f, "Upper clamp.");
        Require(RegionLod.SwitchDistance(8000, fov, 0.75) == 120f, "Tier scale.");
        Require(RegionLod.SwitchDistance(320, fov, 0.75) == 48f, "A weak tier keeps the minimum.");
        Require(RegionLod.DistanceToRegion(16, 16, 16, 0, 0, 0) == 0f, "Inside a region.");
        Require(RegionLod.DistanceToRegion(-6, 16, 40, 0, 0, 0) == 10f, "Nearest point of a region.");
    }

    private static void VerifyHysteresis()
    {
        Require(!RegionLod.WantsFar(false, 105, 100) && RegionLod.WantsFar(true, 105, 100), "Keeps its form above.");
        Require(!RegionLod.WantsFar(false, 95, 100) && RegionLod.WantsFar(true, 95, 100), "Keeps its form below.");
        Require(RegionLod.WantsFar(false, 109, 100) && !RegionLod.WantsFar(true, 91, 100), "Swaps outside the band.");
        Require(!RegionLod.WantsFar(true, 1000, 0), "Off.");
    }

    // A chunk given up at radius r must be outside the streaming range r - 1.
    private static void VerifyDropRadius()
    {
        for (int dx = -5; dx <= 5; dx++)
        for (int dy = -4; dy <= 4; dy++)
        for (int dz = -5; dz <= 5; dz++)
        {
            int radius = RegionLod.ChunkRadius(dx, dy, dz);
            Require(ChunkVisibilityCandidateFilter.IsWithinRenderRange(dx, dy, dz, radius, radius),
                "The radius must contain the chunk.");
            if (radius > 0)
                Require(!ChunkVisibilityCandidateFilter.IsWithinRenderRange(dx, dy, dz, radius - 1, radius - 1),
                    "One less must drop the chunk.");
        }
    }

    private static void VerifyGpuCap()
    {
        GpuViewCap.Reset();
        try
        {
            Require(GpuViewCap.Clamp(12) == 12, "No cap.");
            Require(GpuViewCap.Lower(7) && GpuViewCap.Clamp(12) == 7 && GpuViewCap.Clamp(5) == 5, "Capped.");
            Require(!GpuViewCap.Lower(9) && GpuViewCap.Radius == 7, "Only lowers.");
        }
        finally { GpuViewCap.Reset(); }
        Require(GpuViewCap.Clamp(12) == 12, "Reset.");
    }

    // Lower half material 0, upper half material 1: the far picture must keep both.
    private static void VerifyFarPicture()
    {
        static byte[][] Tiles(byte value) => new[] { Fill(value), Fill(value), Fill(value) };
        static byte[] Fill(byte value) { var t = new byte[1024]; Array.Fill(t, value); return t; }
        var occupancy = new bool[4096];
        var materials = new byte[4096];
        var layers = new ushort[4096];
        for (int i = 0; i < 4096; i++)
        {
            int x = i & 15, y = i >> 8;
            occupancy[i] = x < 12;
            materials[i] = (byte)(y < 8 ? 0 : 1);
            if (occupancy[i]) layers[i] = (ushort)(y < 8 ? 4 : 7);
        }
        byte[][] own = Tiles(1);
        byte[][] palette0 = Tiles(40), palette1 = Tiles(200);
        byte[][]? picture = FarShapePicture.Bake(occupancy, materials, new[] { palette0, palette1 }, own);
        Require(picture is not null, "Two materials need a picture.");
        Require(picture![0][0] == 200 && picture[1][0] == 40, "Top and bottom show what is seen.");
        Require(picture[2][0] == 40 && picture[2][15 * 64] == 200, "Sides keep their bands.");
        Require(picture[0][15 * 4] == 200 && picture[1][15 * 4] == 40, "Gaps take the average colour.");
        Array.Clear(materials);
        Require(FarShapePicture.Bake(occupancy, materials, new[] { palette0 }, own) is null, "One material needs none.");

        for (int i = 0; i < 4096; i++) materials[i] = (byte)((i >> 8) < 8 ? 0 : 1);
        RayShapeEntry entry = RayShapeCache.For(occupancy, materials, 3, new[] { 3, 6 }, 30)!;
        Require(entry.Dominant == 31, "The far box uses the picture.");
        Require(RayShapeCache.For(occupancy, materials, 3, new[] { 3, 6 })!.Dominant != 31, "Else its main material.");

        var registry = new AtlasLayoutRegistry();
        var bases = new Dictionary<string, int>();
        registry.Update(new[]
        {
            new AtlasBlockTextures("a", null, Fill(1), Fill(1), Fill(1)),
            new AtlasBlockTextures("a#far", null, Fill(2), Fill(2), Fill(2), Optional: true)
        }, 3, bases);
        Require(bases.ContainsKey("a") && !bases.ContainsKey("a#far"), "A full atlas drops the picture, not a block.");
    }

    private static void VerifyInsideCube()
    {
        var builder = new FarChunkBuilder();
        builder.SetCube(15, 2, 3, 1);
        var chunks = new Dictionary<(int X, int Y, int Z), FarChunk> { [(-1, 0, 0)] = builder.Build() };
        Require(FarChunk.IsInsideCube(chunks, -0.5f, 2.5f, 3.5f), "An eye in a cube is inside rock.");
        Require(!FarChunk.IsInsideCube(chunks, -0.5f, 3.5f, 3.5f), "Air is not rock.");
        Require(!FarChunk.IsInsideCube(chunks, 15.5f, 2.5f, 3.5f), "Unknown chunks are open.");
    }

    private static void VerifyFarContent()
    {
        var layers = new ushort[RayShapeData.VoxelCount];
        for (int i = 0; i < layers.Length / 2; i++) layers[i] = (ushort)(i % 3 == 0 ? 7 : 4);
        RayShapeEntry half = RayShapeEntry.From(layers)!;
        Require(half.Dominant == 4, "Dominant material.");

        var assembler = new RayChunkAssembler();
        assembler.Add(1, 2, 3, half);
        var builder = new FarChunkBuilder();
        assembler.AddTo(builder);
        FarChunk chunk = builder.Build();
        Require(chunk.Cells is null && chunk.Boxes.Length == 1 &&
            chunk.Boxes[0] == new FarBox(1, 2, 3, 0, 0, 0, 16, 8, 16, 4), "A half shape is its bounds.");

        Array.Fill(layers, (ushort)9);
        var full = new FarChunkBuilder();
        RayShapeEntry.From(layers)!.AddTo(full, 1, 2, 3);
        Require(full.Build().IsCube(1, 2, 3), "A full shape is a cube.");
    }
}
