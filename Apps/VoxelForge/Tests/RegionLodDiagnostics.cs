namespace VoxelForge.Native;

[RegressionSuite]
internal static class RegionLodDiagnostics
{
    public static void RunAll()
    {
        VerifyFarColors();
        VerifySwitchDistance();
        VerifyFiveChunkFarOnlyThreshold();
        VerifyAdaptiveSwitchDistance();
        VerifyLevels();
        VerifyBuildRevision();
        VerifySwap();
        VerifyEdgeBand();
        VerifyShapeMask();
        VerifyCoarseShapes();
        VerifyCoarseCubes();
        VerifyMixedRegionCoarseLod();
        VerifyNoGaps();
        VerifyDropRadius();
        VerifyGpuCap();
        VerifyFarContent();
        VerifyInsideCube();
        VerifyFarChunkFallback();
        VerifyFirstDrawableLevel();
        VerifyIndependentChunkLods();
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
        Require(Math.Abs(RegionLod.SwitchDistance(1888, fov, 1) - 148.7f) < 0.3f, "11 pixel blocks.");
        Require(RegionLod.SwitchDistance(320, fov, 1) == 48f, "Lower clamp.");
        Require(RegionLod.SwitchDistance(8000, fov, 1) == 224f, "Upper clamp.");
        Require(RegionLod.SwitchDistance(8000, fov, 0.75) == 168f, "Tier scale.");
        Require(RegionLod.SwitchDistance(320, fov, 0.75) == 48f, "A weak tier keeps the minimum.");
        Require(RegionLod.DistanceToRegion(16, 16, 16, 0, 0, 0) == 0f, "Inside a region.");
        Require(RegionLod.DistanceToRegion(-6, 16, 40, 0, 0, 0) == 10f, "Nearest point of a region.");
    }

    private static void VerifyFiveChunkFarOnlyThreshold()
    {
        const float switchDistance = RegionLod.MinimumDistance;
        const float fullDetailLimit = switchDistance + RegionLod.Hysteresis + StreamingPolicy.FullDetailMargin;
        Require(fullDetailLimit == 80f, "The minimum far-detail threshold must remain five 16-block chunks.");
        Require(!StreamingPolicy.IsFarOnly(0, 0, 0, 112, 8, 8, 0, 0, 0, switchDistance),
            "Chunks must keep full detail through the five-chunk handoff boundary.");
        Require(StreamingPolicy.IsFarOnly(0, 0, 0, 112.1, 8, 8, 0, 0, 0, switchDistance),
            "Far-only preparation should begin only after the full-detail boundary.");
    }

    private static void VerifyAdaptiveSwitchDistance()
    {
        Require(RegionLod.DistanceToChunk(16, 8, 8, 1, 0, 0) == 0f, "Point inside a chunk.");
        Require(RegionLod.DistanceToChunk(33, 8, 8, 1, 0, 0) == 1f, "Distance to chunk bounds.");
        Require(RegionLod.AdaptiveSwitchDistance(120, FarLodPressure.Normal, 50, 100) == 120f,
            "Normal GPU pressure preserves the hardware-adjusted threshold.");
        Require(RegionLod.AdaptiveSwitchDistance(120, FarLodPressure.High, 0, 100) < 120f,
            "High memory pressure moves simplification closer.");
        Require(RegionLod.AdaptiveSwitchDistance(120, FarLodPressure.Normal, 95, 100) < 120f,
            "High live vertex-buffer utilization moves simplification closer.");
        Require(RegionLod.AdaptiveSwitchDistance(120, FarLodPressure.Critical, 0, 100) >=
            RegionLod.MinimumDistance, "Critical pressure respects the minimum transition distance.");
        Require(RegionLod.AdaptiveSwitchDistance(0, FarLodPressure.Critical, 100, 100) == 0f,
            "Disabled far LOD remains disabled.");
        Require(RegionLod.AdaptiveSwitchDistance(32, FarLodPressure.Critical, 100, 100) <= 32f,
            "Adaptive pressure must not move the LOD threshold farther than the configured base distance.");
    }

    private static void VerifyLevels()
    {
        Require(RegionLod.Level(0, 105, 100) == 0 && RegionLod.Level(1, 105, 100) == 1, "Keeps its form above.");
        Require(RegionLod.Level(0, 95, 100) == 0 && RegionLod.Level(1, 95, 100) == 1, "Keeps its form below.");
        Require(RegionLod.Level(0, 109, 100) == 1 && RegionLod.Level(1, 91, 100) == 0, "Swaps outside the band.");
        Require(RegionLod.Level(1, 1000, 0) == 0, "Off.");
        Require(RegionLod.Wanted(0, false, 95, 100, farOnly: true) == (1, true) &&
            RegionLod.Wanted(1, true, 95, 100, farOnly: false) == (0, true) &&
            RegionLod.Wanted(1, false, 95, 100, farOnly: false) == (1, false),
            "A forced far mesh goes back to chunks in the band.");
        Require(RegionLod.Wanted(1, true, 109, 100, farOnly: false) == (1, false) &&
            RegionLod.Wanted(0, true, 95, 100, farOnly: false) == (0, false), "Forced ends.");
        Require(RegionLod.Level(0, 209, 100) == 2 && RegionLod.Level(2, 195, 100) == 2, "Level 2 at two times.");
        Require(RegionLod.Level(0, 409, 100) == 3 && RegionLod.Level(3, 395, 100) == 3, "Level 3 at four times.");
        Require(RegionLod.CubeSize(1) == 1 && RegionLod.CubeSize(2) == 2 && RegionLod.CubeSize(3) == 4, "Cube sizes.");
    }

    private static void VerifyBuildRevision()
    {
        Require(RegionLod.CanPublishBuild(12, 12), "A build from the current region snapshot may publish.");
        Require(!RegionLod.CanPublishBuild(11, 12), "A stale region build must not replace the current mesh.");
        Require(!RegionLod.CanRetryFailedBuild(12, 12, 4, 4),
            "A failed build must wait rather than spin on the same snapshot and GPU capacity.");
        Require(RegionLod.CanRetryFailedBuild(12, 13, 4, 4) &&
            RegionLod.CanRetryFailedBuild(12, 12, 4, 5),
            "A failed build retries after its input changes or GPU space is freed.");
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

    /// <summary>Far microvoxel blocks of two materials keep both; 3D block pictures are left alone.</summary>
    private static void VerifyFarColors()
    {
        // Stone below, red on top: every 4x4x4 cell has one of the two.
        var layers = new ushort[4096];
        for (int i = 0; i < 4096; i++) layers[i] = (ushort)((i >> 8) < 8 ? 3 : 6);
        ushort[] colors = FarShapeMask.Colors(layers)!;
        Require(colors[0] == 3 && colors[4 * 3] == 6 && colors[63] == 6, "Colour of each sub-cell.");
        var one = new ushort[4096];
        Array.Fill(one, (ushort)3);
        one[0] = 6;
        Require(FarShapeMask.Colors(one) is null, "A speck does not need colours.");

        var assembler = new RayChunkAssembler();
        layers.CopyTo(assembler.Loose(0, 0, 0), 0);
        assembler.Build((_, _, _) => false);
        var builder = new FarChunkBuilder();
        assembler.AddTo(builder);
        builder.SetCube(1, 0, 0, 9);
        FarChunk chunk = builder.Build();
        Require(!chunk.IsCube(0, 0, 0) && chunk.Boxes is [{ Solid: true, Micro: true, Colors: not null }],
            "A full two-material block stays a coloured box.");

        List<PackedVoxelVertex> output = Mesh(new() { [(0, 0, 0)] = chunk }, 1);
        int top = output.Count(v => v.Normal == 0 && v.Layer == 5);
        Require(top == 4 && output.Any(v => v.Normal == 0 && v.Layer == 8), "Red top on the box, cube beside it.");
        Require(output.Any(v => v.Normal == 4 && v.Layer == 4) && output.Any(v => v.Normal == 4 && v.Layer == 7),
            "Both materials on the side.");
        Require(!output.Any(v => v.Normal == 3 && MathF.Abs(Position(v).X - 1f) < 0.01f) &&
                !output.Any(v => v.Normal == 2 && MathF.Abs(Position(v).X - 1f) < 0.01f),
            "The shared side of box and cube is not drawn.");

        List<PackedVoxelVertex> plain = Mesh(new() { [(0, 0, 0)] = chunk }, 1, budget: 0);
        Require(plain.Count > 0 && plain.All(v => v.Layer is 2 or 3 or 4 or 8 or 9 or 10 or 5 or 6 or 7),
            "Over the budget the box is a cube of its main material.");

        // A 3D block with a far picture keeps the picture instead.
        var shape = new bool[4096];
        Array.Fill(shape, true);
        var materials = new byte[4096];
        Array.Fill(materials, (byte)1, 0, 2048);
        RayShapeEntry pictured = RayShapeCache.For(shape, materials, 0, [0, 3], farLayerBase: 30)!;
        var far = new FarChunkBuilder();
        pictured.AddTo(far, 2, 2, 2);
        Require(far.Build().IsCube(2, 2, 2), "A pictured 3D block stays a cube of its picture.");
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
        Require(output.Any(v => (v.Normal & 7) == 1 && MathF.Abs(Position(v).Y - 1.75f) < 0.01f),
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
        builder.SetCube(1, 1, 1, 4);
        builder.SetCube(0, 1, 0, 4);
        var chunks = new Dictionary<(int, int, int), FarChunk> { [(0, 0, 0)] = builder.Build() };
        foreach (int level in new[] { 3 })
        {
            float size = RegionLod.CubeSize(level);
            List<PackedVoxelVertex> output = Mesh(chunks, level);
            Require(output.Count == 6 * 4, "One cube.");
            Require(output.Max(v => Position(v).X) is var x && MathF.Abs(x - size) < 0.01f &&
                MathF.Abs(output.Max(v => Position(v).Y) - size) < 0.01f, "Cube size.");
            // Layers 3, 4 and 5 are the top block's; the bottom block's 0 to 2 are gone.
            Require(output.All(v => v.Layer is >= 3 and <= 5) && output.Any(v => v.Layer == 3), "The top colour.");
        }

        // A pillar stays one block wide.
        var pillar = new FarChunkBuilder();
        for (int y = 0; y < 4; y++) pillar.SetCube(1, y, 1, 1);
        List<PackedVoxelVertex> post = Mesh(new() { [(0, 0, 0)] = pillar.Build() }, 3);
        Require(post.Count > 0 && post.All(v => Position(v).X is >= 0.99f and <= 2.01f &&
            Position(v).Z is >= 0.99f and <= 2.01f) && MathF.Abs(post.Max(v => Position(v).Y) - 4f) < 0.01f,
            "A pillar must keep its outline.");

        // A thin slab stays visible, a thick one keeps its own height.
        var thin = new FarChunkBuilder();
        thin.AddBox(0, 0, 0, 0, 0, 0, 16, 1, 16, 256, 5);
        Require(Mesh(new() { [(0, 0, 0)] = thin.Build() }, 3).Count == 6 * 4, "Thin 3D blocks stay.");
        var half = new FarChunkBuilder();
        half.AddBox(0, 0, 0, 0, 0, 0, 16, 8, 16, 2048, 5);
        List<PackedVoxelVertex> flat = Mesh(new() { [(0, 0, 0)] = half.Build() }, 2);
        Require(flat.Count == 6 * 4 && MathF.Abs(flat.Max(v => Position(v).Y) - 0.5f) < 0.01f &&
            MathF.Abs(flat.Max(v => Position(v).X) - 1f) < 0.01f, "Partial content keeps its bounds.");
    }

    private static void VerifyMixedRegionCoarseLod()
    {
        var builder = new FarChunkBuilder();
        // Separated full cubes create many small faces at level 1.
        for (int z = 0; z < 16; z += 2)
        for (int x = 0; x < 16; x += 2)
        for (int y = 0; y < 8; y++)
            builder.SetCube(x, y, z, (ushort)(1 + (x + z) % 3));

        // A partial 3D shape in the same region must not force those full cubes back to
        // level-1 geometry. Its tight bounds and material remain represented at LOD3.
        builder.AddBox(15, 15, 15, 1, 2, 3, 15, 14, 15, 1000, 8);
        var chunks = new Dictionary<(int, int, int), FarChunk> { [(0, 0, 0)] = builder.Build() };
        List<PackedVoxelVertex> fullDetail = Mesh(chunks, 1);
        List<PackedVoxelVertex> coarse = Mesh(chunks, 3);

        Require(coarse.Count < fullDetail.Count,
            $"A mixed region did not reduce its ordinary cube geometry ({fullDetail.Count} -> {coarse.Count} vertices).");
        Require(coarse.Any(v => v.Layer is >= 7 and <= 12 &&
            Position(v).X >= 15.0f && Position(v).Y >= 15.0f && Position(v).Z >= 15.0f),
            "The custom 3D shape disappeared from the coarse mixed-region mesh.");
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
                List<PackedVoxelVertex> output = Mesh(chunks, level);
                // Seen along each axis, nothing may show through a block, and nothing may
                // stick out farther than the coarse cell that holds it.
                for (int face = 0; face < 6; face++)
                {
                    var drawn = new float[32, 32];
                    for (int u = 0; u < 32; u++)
                    for (int v = 0; v < 32; v++)
                        drawn[u, v] = float.MaxValue;
                    bool positive = face % 2 == 0;
                    int axis = face switch { 0 or 1 => 1, 2 or 3 => 0, _ => 2 };
                    // Depth counts from the side the face looks to; u and v are the other axes.
                    (float D, float U, float V) Split(PackedVoxelVertex vertex)
                    {
                        var (x, y, z) = Position(vertex);
                        var (d, u, v) = axis switch { 0 => (x, y, z), 1 => (y, x, z), _ => (z, x, y) };
                        return (positive ? 32 - d : d, u, v);
                    }
                    for (int q = 0; q < output.Count; q += 4)
                    {
                        if ((output[q].Normal & 7) != face) continue;
                        var corners = Enumerable.Range(q, 4).Select(i => Split(output[i])).ToArray();
                        for (int u = (int)MathF.Round(corners.Min(c => c.U)); u < (int)MathF.Round(corners.Max(c => c.U)); u++)
                        for (int v = (int)MathF.Round(corners.Min(c => c.V)); v < (int)MathF.Round(corners.Max(c => c.V)); v++)
                            drawn[u, v] = Math.Min(drawn[u, v], corners[0].D);
                    }
                    int First(int u, int v)
                    {
                        for (int d = 0; d < 32; d++)
                        {
                            int at = positive ? 31 - d : d;
                            if (axis switch { 0 => cube[at, u, v], 1 => cube[u, at, v], _ => cube[u, v, at] }) return d;
                        }
                        return int.MaxValue;
                    }
                    for (int u = 0; u < 32; u++)
                    for (int v = 0; v < 32; v++)
                    {
                        int fine = First(u, v), coarse = int.MaxValue;
                        for (int i = 0; i < s * s; i++)
                            coarse = Math.Min(coarse, First(u / s * s + i % s, v / s * s + i / s));
                        if (fine != int.MaxValue)
                            Require(drawn[u, v] <= fine + 0.01f, $"Level {level} left a hole.");
                        if (drawn[u, v] != float.MaxValue)
                            Require(coarse != int.MaxValue && drawn[u, v] >= coarse / s * s - 0.01f,
                                $"Level {level} grew past its cell.");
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
            // LOD3 aggregates 4x4x4 cells, so its complete neighbour must cover
            // the entire 4x4 coarse face; one filled cell is deliberately incomplete.
            for (int y = 0; y < 4; y++)
            for (int z = 0; z < 4; z++)
                if (complete || (y == 0 && z == 0)) next.SetCube(0, y, z, 1);
            var chunks = new Dictionary<(int, int, int), FarChunk> { [(1, 0, 0)] = mine.Build(), [(2, 0, 0)] = next.Build() };
            bool faced = Mesh(chunks, 3).Any(v => (v.Normal & 7) == 2);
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
            Require(!GpuViewCap.Raise(8, 9) && GpuViewCap.Radius == 7, "A raise decided before a lowering is dropped.");
            Require(!GpuViewCap.Raise(7, 6) && GpuViewCap.Raise(7, 8) && GpuViewCap.Radius == 8, "One ring back.");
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

    private static void VerifyFarChunkFallback()
    {
        var builder = new FarChunkBuilder();
        builder.SetCube(0, 0, 0, 1);
        builder.SetCube(15, 15, 15, 2);
        builder.AddBox(8, 8, 8, 0, 0, 0, 16, 8, 16, 1024, 3);

        FarChunk chunk = builder.Build();
        for (int z = -2; z <= -1; z++)
        for (int y = -2; y <= -1; y++)
        for (int x = -2; x <= -1; x++)
        {
            PackedVoxelVertex[] fallback = FarRegionMesher.BuildChunkFallback(chunk, x, y, z);
            Require(fallback.Length > 0 && fallback.Length % 4 == 0,
                "A nonempty far-only chunk must produce complete fallback quads.");
            float minX = (x & 1) * 16, minY = (y & 1) * 16, minZ = (z & 1) * 16;
            for (int i = 0; i < fallback.Length; i++)
            {
                var position = Position(fallback[i]);
                Require(position.X >= minX - 0.01f && position.X <= minX + 16.01f &&
                    position.Y >= minY - 0.01f && position.Y <= minY + 16.01f &&
                    position.Z >= minZ - 0.01f && position.Z <= minZ + 16.01f,
                    "Fallback geometry escaped its owning 16^3 chunk in region-local coordinates.");
            }
        }

        Require(FarRegionMesher.BuildChunkFallback(new FarChunk(null, Array.Empty<FarBox>()),
            -1, -1, -1).Length == 0, "An empty far chunk produced fallback geometry.");

        PackedVoxelVertex[] shapedExpected = FarRegionMesher.BuildChunkLod(chunk, 0, 0, 0, level: 1);
        PackedVoxelVertex[] shapedFallback = FarRegionMesher.BuildChunkFallback(chunk, 0, 0, 0);
        Require(shapedFallback.SequenceEqual(shapedExpected),
            "The far-only fallback must preserve finer geometry for custom and microvoxel content.");

        var cubeBuilder = new FarChunkBuilder();
        cubeBuilder.SetCube(0, 0, 0, 1);
        cubeBuilder.SetCube(15, 15, 15, 2);
        FarChunk cubes = cubeBuilder.Build();
        PackedVoxelVertex[] cubeExpected = FarRegionMesher.BuildChunkLod(cubes, 0, 0, 0, level: 2);
        PackedVoxelVertex[] cubeFallback = FarRegionMesher.BuildChunkFallback(cubes, 0, 0, 0);
        Require(cubeFallback.SequenceEqual(cubeExpected),
            "Cube-only fallback must retain the lower upload cost of level 2.");
    }

    private static void VerifyFirstDrawableLevel()
    {
        Require(RegionLod.FirstDrawableLevel(false, false, false) == 0,
            "No unavailable far mesh may be treated as drawable.");
        Require(RegionLod.FirstDrawableLevel(true, true, true) == 1,
            "The full-fidelity far mesh must be preferred as the first visible fallback.");
        Require(RegionLod.FirstDrawableLevel(false, true, true) == 2 &&
            RegionLod.FirstDrawableLevel(false, false, true) == 3,
            "A coarser far mesh is selected only when all finer levels are unavailable.");
    }

    private static void VerifyIndependentChunkLods()
    {
        var builder = new FarChunkBuilder();
        builder.SetCube(0, 0, 0, 1);
        builder.SetCube(15, 15, 15, 2);
        FarChunk chunk = builder.Build();

        const int chunkX = -1, chunkY = 2, chunkZ = 3;
        float minX = (chunkX & 1) * 16, minY = (chunkY & 1) * 16, minZ = (chunkZ & 1) * 16;
        float maxX = minX + 16, maxY = minY + 16, maxZ = minZ + 16;
        foreach (int level in Enumerable.Range(1, RegionLod.Levels))
        {
            PackedVoxelVertex[] vertices = FarRegionMesher.BuildChunkLod(chunk, chunkX, chunkY, chunkZ, level);
            Require(vertices.Length > 0 && vertices.Length % 4 == 0,
                $"Independent chunk LOD {level} must produce complete quads.");
            bool negativeX = false, positiveX = false, negativeY = false, positiveY = false,
                negativeZ = false, positiveZ = false;
            foreach (PackedVoxelVertex vertex in vertices)
            {
                var p = Position(vertex);
                Require(p.X >= minX - 0.01f && p.X <= maxX + 0.01f &&
                    p.Y >= minY - 0.01f && p.Y <= maxY + 0.01f &&
                    p.Z >= minZ - 0.01f && p.Z <= maxZ + 0.01f,
                    $"Independent chunk LOD {level} crossed its owning chunk boundary.");
                negativeX |= MathF.Abs(p.X - minX) < 0.01f && vertex.Normal == 3;
                positiveX |= MathF.Abs(p.X - maxX) < 0.01f && vertex.Normal == 2;
                negativeY |= MathF.Abs(p.Y - minY) < 0.01f && vertex.Normal == 1;
                positiveY |= MathF.Abs(p.Y - maxY) < 0.01f && vertex.Normal == 0;
                negativeZ |= MathF.Abs(p.Z - minZ) < 0.01f && vertex.Normal == 5;
                positiveZ |= MathF.Abs(p.Z - maxZ) < 0.01f && vertex.Normal == 4;
            }
            Require(negativeX && positiveX && negativeY && positiveY && negativeZ && positiveZ,
                $"Independent chunk LOD {level} must retain all six outer boundary faces.");

            // The adjacent chunk owns its own opposing boundary face. Its build cannot
            // cull the face above because the two chunks are never passed to one mesher.
            PackedVoxelVertex[] adjacent = FarRegionMesher.BuildChunkLod(chunk, 0, chunkY, chunkZ, level);
            bool adjacentNegativeX = false;
            foreach (PackedVoxelVertex vertex in adjacent)
            {
                var p = Position(vertex);
                adjacentNegativeX |= MathF.Abs(p.X) < 0.01f && vertex.Normal == 3;
            }
            Require(adjacentNegativeX, $"Adjacent chunk LOD {level} lost its independently owned boundary face.");
        }

        Require(FarRegionMesher.BuildChunkLod(new FarChunk(null, Array.Empty<FarBox>()),
            chunkX, chunkY, chunkZ, 3).Length == 0, "An empty independent chunk produced geometry.");
        Require(!(IndexedChunkMesh.Empty with { Far = chunk }).IsEmpty,
            "A chunk with only far geometry must remain resident for independent LOD drawing.");
        Require((IndexedChunkMesh.Empty with { Far = new FarChunk(null, Array.Empty<FarBox>()) }).IsEmpty,
            "An empty far snapshot must not keep an empty chunk resident.");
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
            chunk.Boxes[0] == new FarBox(1, 2, 3, 0, 0, 0, 16, 8, 16, 4, FarShapeMask.Of(layers), Fine: FarShapeMask.Fine(layers)),
            "A half shape keeps its bounds and its 4x4x4 form.");

        Array.Fill(layers, (ushort)9);
        var full = new FarChunkBuilder();
        RayShapeEntry.From(layers)!.AddTo(full, 1, 2, 3);
        Require(full.Build().IsCube(1, 2, 3), "A full shape is a cube.");
    }
}
