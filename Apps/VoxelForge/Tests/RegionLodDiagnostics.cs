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
