namespace VoxelForge.Native;

[RegressionSuite]
internal static class RegionLodDiagnostics
{
    public static void RunAll()
    {
        VerifySwitchDistance();
        VerifyLevels();
        VerifySwap();
        VerifyEdgeBand();
        VerifyShapeMask();
        VerifyCoarseShapes();
        VerifyCoarseCubes();
        VerifyNoGaps();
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

    private static void VerifyLevels()
    {
        Require(RegionLod.Level(0, 105, 100) == 0 && RegionLod.Level(1, 105, 100) == 1, "Keeps its form above.");
        Require(RegionLod.Level(0, 95, 100) == 0 && RegionLod.Level(1, 95, 100) == 1, "Keeps its form below.");
        Require(RegionLod.Level(0, 109, 100) == 1 && RegionLod.Level(1, 91, 100) == 0, "Swaps outside the band.");
        Require(RegionLod.Level(1, 1000, 0) == 0, "Off.");
        Require(RegionLod.Level(0, 399, 100) == 1 && RegionLod.Level(0, 409, 100) == 2 &&
            RegionLod.Level(2, 395, 100) == 2 && RegionLod.Level(2, 391, 100) == 1, "Level 2 at four times.");
        Require(RegionLod.Level(0, 809, 100) == 3 && RegionLod.Level(3, 795, 100) == 3 &&
            RegionLod.Level(2, 805, 100) == 2, "Level 3 at eight times.");
        Require(RegionLod.CubeSize(1) == 1 && RegionLod.CubeSize(2) == 2 && RegionLod.CubeSize(3) == 4, "Cube sizes.");
    }

    private static void VerifySwap()
    {
        var swap = new LevelSwap();
        swap.Update(1, false, 0);
        Require(swap.Level == 0 && !swap.Swapping, "Chunks stay until the mesh is ready.");
        swap.Update(1, true, 1000);
        Require(swap.Level == 1 && swap.From == 0 && swap.Step(1000) == 0, "The swap starts.");
        swap.Update(0, true, 1125);
        Require(swap.Level == 1 && swap.From == 0 && swap.Step(1125) == 8, "A running swap finishes first.");
        swap.Update(1, true, 1250);
        Require(!swap.Swapping && swap.Level == 1, "Done after 250 ms.");
        swap.Update(2, true, 2000);
        swap.Drop();
        Require(swap.Level == 0 && !swap.Swapping, "A lost mesh falls back to the chunks.");

        // Both halves together draw every dot value exactly once, at every step.
        for (int step = 0; step <= RegionFade.Steps; step++)
        {
            int incoming = 0;
            for (int dot = 0; dot < 16; dot++)
            {
                bool coming = RegionFade.Keeps(RegionFade.Code(true, step), dot);
                bool going = RegionFade.Keeps(RegionFade.Code(false, step), dot);
                Require(coming != going, "The halves overlap or leave a hole.");
                if (coming) incoming++;
            }
            Require(incoming == step, "The incoming share follows the time.");
        }
        Require(RegionFade.Keeps(0, 0) && RegionFade.Keeps(0, 15), "No fade draws everything.");
    }

    private static void VerifyEdgeBand()
    {
        Require(!RegionLod.TouchesEdge(16, 16, 16, 0, 0, 0, 100, 100), "The camera's region is inside.");
        Require(RegionLod.TouchesEdge(16, 16, 16, 3, 0, 0, 100, 100) &&
            !RegionLod.TouchesEdge(16, 16, 16, 1, 0, 0, 100, 100), "The farthest corner decides.");
        Require(RegionLod.TouchesEdge(16, 16, 16, 0, 3, 0, 100, 100), "Height has its own limit.");
    }

    private static ushort[] Voxels(Func<int, int, int, bool> filled)
    {
        var layers = new ushort[4096];
        for (int i = 0; i < 4096; i++)
            if (filled(i & 15, i >> 8, (i >> 4) & 15)) layers[i] = 3;
        return layers;
    }

    private static void VerifyShapeMask()
    {
        Require(FarShapeMask.Of(Voxels((_, y, _) => y < 8)) == 0x00FF_00FF_00FF_00FFUL,
            "A slab is the lower two layers.");
        Require(FarShapeMask.Of(Voxels((x, y, z) => x == 0 && z == 0)) == 0, "A thread is below half.");
        Require(FarShapeMask.Of(Voxels((x, y, z) => x >= 12 && y < 4 && z < 4)) == 1UL << 3, "Bit order.");
        Require(FarShapeMask.Of(Voxels((x, y, z) => x < 4 && y >= 12 && z < 4)) == 1UL << 12 &&
            FarShapeMask.Of(Voxels((x, y, z) => x < 4 && y < 4 && z >= 12)) == 1UL << 48, "Y then Z.");
    }

    private static List<PackedVoxelVertex> Mesh(Dictionary<(int, int, int), FarChunk> chunks, int level,
        int budget = FarRegionMesher.ShapeQuadBudget)
    {
        var output = new List<PackedVoxelVertex>();
        FarRegionMesher.Build((x, y, z) => chunks.GetValueOrDefault((x, y, z)), output, default, level, budget);
        return output;
    }

    private static (float X, float Y, float Z) Position(PackedVoxelVertex v) =>
        (PackedVoxelVertexBuilder.DecodePosition(v.X), PackedVoxelVertexBuilder.DecodePosition(v.Y),
            PackedVoxelVertexBuilder.DecodePosition(v.Z));

    private static void VerifyCoarseShapes()
    {
        // A table: a top on four legs. Its bounds are the whole cell.
        ushort[] table = Voxels((x, y, z) => y >= 12 || ((x < 4 || x >= 12) && (z < 4 || z >= 12)));
        ulong mask = FarShapeMask.Of(table);
        var builder = new FarChunkBuilder();
        builder.AddBox(1, 1, 1, 0, 0, 0, 16, 16, 16, 1600, 5, mask);
        var one = new Dictionary<(int, int, int), FarChunk> { [(0, 0, 0)] = builder.Build() };
        List<PackedVoxelVertex> output = Mesh(one, 1);
        Require(output.Count > 6 * 4, "The legs must stay apart.");
        Require(output.Any(v => v.Normal == 1 && MathF.Abs(Position(v).Y - 1.75f) < 0.01f),
            "The underside of the top is missing.");
        Require(Mesh(one, 1, budget: 4).Count == 6 * 4, "Over the budget a shape is its bounds.");

        // Plain bounds hide each other too, but only where one covers the whole face.
        var row = new FarChunkBuilder();
        row.AddBox(1, 1, 1, 0, 0, 0, 16, 16, 16, 4000, 5);
        row.AddBox(2, 1, 1, 0, 0, 0, 16, 8, 16, 2000, 5);
        Require(Mesh(new() { [(0, 0, 0)] = row.Build() }, 1).Count == 11 * 4, "Only the covered face may go.");

        // Two full-mask neighbours hide the faces between them.
        var two = new FarChunkBuilder();
        two.AddBox(1, 1, 1, 0, 0, 0, 16, 16, 16, 4000, 5, ulong.MaxValue);
        two.AddBox(2, 1, 1, 0, 0, 0, 16, 16, 16, 4000, 5, ulong.MaxValue);
        Require(Mesh(new() { [(0, 0, 0)] = two.Build() }, 1).Count == 10 * 4, "Shared shape faces stay.");

        // The bounds clip the mask: a 2 voxel plate does not become 4 voxels thick.
        var plate = new FarChunkBuilder();
        plate.AddBox(0, 0, 0, 0, 0, 0, 16, 2, 16, 512, 5, FarShapeMask.Of(Voxels((_, y, _) => y < 2)));
        Require(Mesh(new() { [(0, 0, 0)] = plate.Build() }, 1).Max(v => Position(v).Y) <= 0.126f, "Too thick.");
    }

    private static void VerifyCoarseCubes()
    {
        var builder = new FarChunkBuilder();
        builder.SetCube(0, 0, 0, 1);
        builder.SetCube(1, 1, 0, 4);
        builder.SetCube(0, 1, 0, 4);
        var chunks = new Dictionary<(int, int, int), FarChunk> { [(0, 0, 0)] = builder.Build() };
        foreach (int level in new[] { 2, 3 })
        {
            float size = RegionLod.CubeSize(level);
            List<PackedVoxelVertex> output = Mesh(chunks, level);
            Require(output.Count == 6 * 4, "One cube.");
            Require(output.Max(v => Position(v).X) is var x && MathF.Abs(x - size) < 0.01f &&
                MathF.Abs(output.Max(v => Position(v).Y) - size) < 0.01f, "Cube size.");
            // Layers 3, 4 and 5 are the top block's; the bottom block's 0 to 2 are gone.
            Require(output.All(v => v.Layer is >= 3 and <= 5) && output.Any(v => v.Layer == 3), "The top colour.");
        }

        // A thin slab is not enough for a coarse cube, a thick one keeps its own height.
        var thin = new FarChunkBuilder();
        thin.AddBox(0, 0, 0, 0, 0, 0, 16, 1, 16, 256, 5);
        Require(Mesh(new() { [(0, 0, 0)] = thin.Build() }, 2).Count == 0, "Dust must go.");
        var half = new FarChunkBuilder();
        half.AddBox(0, 0, 0, 0, 0, 0, 16, 8, 16, 2048, 5);
        List<PackedVoxelVertex> flat = Mesh(new() { [(0, 0, 0)] = half.Build() }, 2);
        Require(flat.Count == 6 * 4 && MathF.Abs(flat.Max(v => Position(v).Y) - 0.5f) < 0.01f &&
            MathF.Abs(flat.Max(v => Position(v).X) - 1f) < 0.01f, "Partial content keeps its bounds.");
    }

    // Whatever level draws a region, every block of it lies inside what is drawn, and a face on
    // the region border is left out only where the neighbour is solid.
    private static void VerifyNoGaps()
    {
        var random = new Random(11);
        foreach (int density in new[] { 3, 30, 85 })
        {
            var cube = new bool[32, 32, 32];
            var chunks = new Dictionary<(int, int, int), FarChunk>();
            for (int cz = 0; cz < 2; cz++)
            for (int cy = 0; cy < 2; cy++)
            for (int cx = 0; cx < 2; cx++)
            {
                var builder = new FarChunkBuilder();
                for (int z = 0; z < 16; z++)
                for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                    if (random.Next(100) < density)
                    {
                        cube[cx * 16 + x, cy * 16 + y, cz * 16 + z] = true;
                        builder.SetCube(x, y, z, (ushort)(1 + 3 * random.Next(3)));
                    }
                chunks[(cx, cy, cz)] = builder.Build();
            }

            foreach (int level in new[] { 1, 2, 3 })
            {
                int s = RegionLod.CubeSize(level);
                // Fill the drawn surface by parity along X: a face pair bounds solid space.
                var flips = new bool[33, 32, 32];
                List<PackedVoxelVertex> output = Mesh(chunks, level);
                for (int q = 0; q < output.Count; q += 4)
                {
                    if (output[q].Normal is not (2 or 3)) continue;
                    var corners = Enumerable.Range(q, 4).Select(i => Position(output[i])).ToArray();
                    int x = (int)MathF.Round(corners[0].X);
                    for (int y = (int)MathF.Round(corners.Min(c => c.Y)); y < (int)MathF.Round(corners.Max(c => c.Y)); y++)
                    for (int z = (int)MathF.Round(corners.Min(c => c.Z)); z < (int)MathF.Round(corners.Max(c => c.Z)); z++)
                        flips[x, y, z] ^= true;
                }
                for (int y = 0; y < 32; y++)
                for (int z = 0; z < 32; z++)
                {
                    bool inside = false;
                    for (int x = 0; x < 32; x++)
                    {
                        inside ^= flips[x, y, z];
                        bool any = false;
                        for (int i = 0; i < s * s * s && !any; i++)
                            any = cube[x / s * s + i % s, y / s * s + i / s % s, z / s * s + i / (s * s)];
                        Require(inside == any, $"Level {level} drew a wrong cell.");
                    }
                }
            }
        }

        // The neighbour across +X fills only part of the area behind a coarse face: keep the face.
        foreach (bool complete in new[] { false, true })
        {
            var mine = new FarChunkBuilder();
            mine.SetCube(15, 0, 0, 1);
            var next = new FarChunkBuilder();
            for (int y = 0; y < 2; y++)
            for (int z = 0; z < 2; z++)
                if (complete || y + z == 0) next.SetCube(0, y, z, 1);
            var chunks = new Dictionary<(int, int, int), FarChunk> { [(1, 0, 0)] = mine.Build(), [(2, 0, 0)] = next.Build() };
            bool faced = Mesh(chunks, 2).Any(v => v.Normal == 2);
            Require(faced != complete, "A border face must go only behind a solid area.");
        }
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
            chunk.Boxes[0] == new FarBox(1, 2, 3, 0, 0, 0, 16, 8, 16, 4, FarShapeMask.Of(layers)),
            "A half shape keeps its bounds and its 4x4x4 form.");

        Array.Fill(layers, (ushort)9);
        var full = new FarChunkBuilder();
        RayShapeEntry.From(layers)!.AddTo(full, 1, 2, 3);
        Require(full.Build().IsCube(1, 2, 3), "A full shape is a cube.");
    }
}
