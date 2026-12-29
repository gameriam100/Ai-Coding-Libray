namespace VoxelForge.Native;

internal static class BakedChunkMesherDiagnostics
{
    private static void VerifyShapePreservesGeometryAndMaterials()
    {
        var occupancy = new bool[16 * 16 * 16];
        var materials = new byte[16 * 16 * 16];
        occupancy[0] = true;
        occupancy[1] = true;
        materials[0] = 0;
        materials[1] = 1;

        BakedBlockShape solidColorShape = BakedBlockShape.For(occupancy, null, null);
        if (solidColorShape.Quads.Any(quad => quad.Height > 1))
            throw new InvalidOperationException("Custom shape baking inflated a thin shape.");

        var separatedLayers = new bool[16 * 16 * 16];
        separatedLayers[0] = true;
        separatedLayers[2 * 16 * 16] = true;
        BakedBlockShape layeredShape = BakedBlockShape.For(separatedLayers, null, null);
        if (!layeredShape.Quads.Any(quad => quad.Face == 0 && quad.Plane == 3))
            throw new InvalidOperationException("Custom shape baking dropped a later slice with a reused material.");

        BakedBlockShape shape = BakedBlockShape.For(occupancy, materials, ["red", "blue"]);
        if (shape.Quads.Max(quad => quad.Plane) != 2)
            throw new InvalidOperationException("Custom shape baking changed the source voxel dimensions.");
        if (!shape.Quads.Any(quad => quad.Material == 0) ||
            !shape.Quads.Any(quad => quad.Material == 1))
            throw new InvalidOperationException("Custom shape baking lost a per-voxel material.");

        var lookup = new BakedBlockShapeLookup();
        BakedBlockShape first = lookup.GetOrBake("immutable-shape", occupancy, materials, ["red", "blue"]);
        BakedBlockShape second = lookup.GetOrBake("immutable-shape", occupancy, materials, ["red", "blue"]);
        if (!ReferenceEquals(first, second) || lookup.Count != 1)
            throw new InvalidOperationException("Repeated custom block placements did not share their baked shape.");
    }

    private static void VerifyFaceCullingSetting()
    {
        BakedBlockShape cube = BakedBlockShape.Cube;
        BakedPlacement[] placements =
        [
            new BakedPlacement(0, 0, 0, 0, cube, null),
            new BakedPlacement(1, 0, 0, 0, cube, null)
        ];
        BakedBlockShape? ShapeAt(int x, int y, int z) =>
            (x, y, z) is (0, 0, 0) or (1, 0, 0) ? cube : null;

        var culled = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(placements, static (_, _, _) => false, ShapeAt,
            static (_, _, _, _) => 7, true, 0, 0, 0,
            culled, CancellationToken.None);

        var unculled = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(placements, static (_, _, _) => false, ShapeAt,
            static (_, _, _, _) => 7, false, 0, 0, 0,
            unculled, CancellationToken.None);

        if (unculled.Count <= culled.Count)
            throw new InvalidOperationException("Disabling block face culling did not restore shared internal faces.");
    }

    private static void VerifyPartialCustomNeighborsPreserveExposedGeometry()
    {
        var leftData = new bool[16 * 16 * 16];
        var rightData = new bool[16 * 16 * 16];
        leftData[15] = true;   // +X boundary, row 0, column 0
        rightData[16] = true; // -X boundary, row 0, column 1
        BakedBlockShape left = BakedBlockShape.For(leftData, null, null);
        BakedBlockShape right = BakedBlockShape.For(rightData, null, null);
        BakedPlacement[] placements =
        [
            new BakedPlacement(0, 0, 0, 0, left, null),
            new BakedPlacement(1, 0, 0, 0, right, null)
        ];
        BakedBlockShape? ShapeAt(int x, int y, int z) => (x, y, z) switch
        {
            (0, 0, 0) => left,
            (1, 0, 0) => right,
            _ => null
        };

        var culled = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(placements, (x, y, z) => ShapeAt(x, y, z) is not null,
            ShapeAt, static (_, _, _, _) => 7, true, 0, 0, 0, culled, CancellationToken.None);

        var full = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(placements, (x, y, z) => ShapeAt(x, y, z) is not null,
            ShapeAt, static (_, _, _, _) => 7, false, 0, 0, 0, full, CancellationToken.None);

        if (culled.Count != full.Count)
            throw new InvalidOperationException(
                "Adjacent partial custom blocks must keep boundary faces that the neighboring shape does not cover.");
    }

    private static void VerifyPartialNeighborsDoNotHideCustomBlockDetail()
    {
        var centerData = new bool[16 * 16 * 16];
        centerData[8 + 16 * (8 + 16 * 8)] = true;
        var neighborData = new bool[16 * 16 * 16];
        neighborData[0] = true;
        BakedBlockShape center = BakedBlockShape.For(centerData, null, null);
        BakedBlockShape partialNeighbor = BakedBlockShape.For(neighborData, null, null);

        BakedBlockShape? ShapeAt(int x, int y, int z) => (x, y, z) switch
        {
            (1, 1, 1) => center,
            (2, 1, 1) or (0, 1, 1) or
            (1, 2, 1) or (1, 0, 1) or
            (1, 1, 2) or (1, 1, 0) => partialNeighbor,
            _ => null
        };

        var output = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(
            [new BakedPlacement(1, 1, 1, 0, center, null)],
            (x, y, z) => ShapeAt(x, y, z) is not null,
            ShapeAt, static (_, _, _, _) => 7, true, 0, 0, 0, output, CancellationToken.None);

        if (output.Count != center.Quads.Length * 4 || center.DetailQuadCount == 0)
            throw new InvalidOperationException(
                "Interior geometry must remain visible when neighboring custom blocks only partially cover their faces.");
    }

    private static void VerifyCoplanarInteriorFacesMergeAcrossPlacements()
    {
        var leftData = new bool[16 * 16 * 16];
        var rightData = new bool[16 * 16 * 16];
        leftData[15 + 16 * (8 + 16 * 8)] = true;
        rightData[0 + 16 * (8 + 16 * 8)] = true;
        BakedBlockShape left = BakedBlockShape.For(leftData, null, null);
        BakedBlockShape right = BakedBlockShape.For(rightData, null, null);
        if (left.DetailQuadCount == 0 || right.DetailQuadCount == 0)
            throw new InvalidOperationException("The merge fixture must contain interior microvoxel faces.");

        var leftPlacement = new BakedPlacement(0, 0, 0, 12, left, null);
        var rightPlacement = new BakedPlacement(1, 0, 0, 12, right, null);
        static int CountInner(IReadOnlyList<PackedVoxelVertex> vertices) =>
            vertices.Count(vertex => (vertex.Normal & PackedVoxelVertexBuilder.InnerFace) != 0);

        var leftOnly = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build([leftPlacement], static (_, _, _) => false, static (_, _, _) => null,
            static (_, _, _, _) => 7, false, 0, 0, 0, leftOnly, CancellationToken.None);
        var rightOnly = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build([rightPlacement], static (_, _, _) => false, static (_, _, _) => null,
            static (_, _, _, _) => 7, false, 0, 0, 0, rightOnly, CancellationToken.None);
        var combined = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build([leftPlacement, rightPlacement], static (_, _, _) => false,
            static (_, _, _) => null, static (_, _, _, _) => 7, false, 0, 0, 0,
            combined, CancellationToken.None);

        if (CountInner(combined) >= CountInner(leftOnly) + CountInner(rightOnly))
            throw new InvalidOperationException(
                "Compatible coplanar interior faces from adjacent placements were not merged.");
        if (combined.Count % 4 != 0)
            throw new InvalidOperationException("Merged custom geometry must contain complete quads.");
        if (combined.Any(vertex => vertex.Layer < 12 || vertex.Layer > 14 ||
            vertex.Sunlight != byte.MaxValue || vertex.Reserved != 0))
            throw new InvalidOperationException(
                "Merging interior faces changed their material or lighting attributes.");
    }

    private static void VerifyParallelBuildScratchIsolation()
    {
        var data = new bool[16 * 16 * 16];
        for (int y = 4; y < 12; y++)
        for (int z = 3; z < 13; z++)
        for (int x = 2; x < 14; x++)
            data[x + 16 * (z + 16 * y)] = true;
        BakedBlockShape shape = BakedBlockShape.For(data, null, null);
        BakedPlacement[] placements =
        [
            new BakedPlacement(0, 0, 0, 12, shape, null),
            new BakedPlacement(1, 0, 0, 12, shape, null),
            new BakedPlacement(0, 1, 0, 12, shape, null)
        ];

        List<PackedVoxelVertex> Build()
        {
            var result = new List<PackedVoxelVertex>();
            BakedChunkMesher.Build(placements, static (_, _, _) => false,
                static (_, _, _) => null, static (_, _, _, _) => 7, false,
                0, 0, 0, result, CancellationToken.None);
            return result;
        }

        PackedVoxelVertex[] expected = Build().ToArray();
        Parallel.For(0, 8, _ =>
        {
            PackedVoxelVertex[] actual = Build().ToArray();
            if (!actual.SequenceEqual(expected))
                throw new InvalidOperationException(
                    "Concurrent chunk meshing shared or corrupted temporary plane-row scratch.");
        });
    }

    private static void VerifyCoarseRayFallbackRemainsDrawable()
    {
        var layers = new ushort[4096];
        for (int i = 0; i < layers.Length; i++)
        {
            int x = i & 15, z = (i >> 4) & 15, y = i >> 8;
            if (((x + y + z) & 1) == 0) layers[i] = 13;
        }

        RayShapeEntry entry = RayShapeEntry.From(layers) ??
            throw new InvalidOperationException("The fallback fixture did not create a ray shape.");
        var builder = new FarChunkBuilder();
        entry.AddTo(builder, 2, 3, 4);
        FarChunk fallbackChunk = builder.Build();
        PackedVoxelVertex[] fallback = FarRegionMesher.BuildChunkFallback(fallbackChunk, 0, 0, 0);
        if (fallback.Length == 0 || (fallback.Length & 3) != 0)
            throw new InvalidOperationException("A complex ray shape must produce complete fallback mesh quads.");
    }

    private static void VerifyRaySplit()
    {
        var slabData = new bool[4096];
        for (int i = 0; i < 4096; i++) slabData[i] = i < 2048;
        var checker = new bool[4096];
        for (int i = 0; i < 4096; i++) checker[i] = (((i & 15) + (i >> 4 & 15) + (i >> 8)) & 1) == 0;
        BakedBlockShape slab = BakedBlockShape.For(slabData, null, null);
        BakedBlockShape noisy = BakedBlockShape.For(checker, null, null);
        var mesh = new List<BakedPlacement>();
        var ray = new List<BakedPlacement>();
        BakedChunkMesher.Split(
            [new BakedPlacement(0, 0, 0, 0, slab, null), new BakedPlacement(1, 0, 0, 0, noisy, null)], mesh, ray);
        if (mesh.Count != 1 || mesh[0].Shape != slab || ray.Count != 1 || ray[0].Shape != noisy)
            throw new InvalidOperationException("Simple shapes are meshed and complex shapes ray traced.");

        // A chunk's complex shapes are meshed only while all of them fit the budget.
        int quads = noisy.Quads.Length;
        BakedPlacement[] pair = [new(0, 0, 0, 0, noisy, null), new(1, 0, 0, 0, noisy, null), new(2, 0, 0, 0, slab, null)];
        mesh.Clear(); ray.Clear();
        BakedChunkMesher.Split(pair[1..], mesh, ray, quads);
        if (mesh.Count != 2 || ray.Count != 0)
            throw new InvalidOperationException("One complex shape within the budget must be meshed.");
        mesh.Clear(); ray.Clear();
        BakedChunkMesher.Split(pair, mesh, ray, 2 * quads - 1);
        if (mesh.Count != 1 || mesh[0].Shape != slab || ray.Count != 2)
            throw new InvalidOperationException("Complex shapes past the budget must be ray traced together.");
        if (!(BakedChunkMesher.ComplexQuadBudget(HardwareTier.Low) < BakedChunkMesher.ComplexQuadBudget(HardwareTier.Mid) &&
            BakedChunkMesher.ComplexQuadBudget(HardwareTier.Mid) < BakedChunkMesher.ComplexQuadBudget(HardwareTier.High)))
            throw new InvalidOperationException("A stronger tier must have the larger budget.");

        // A shape with interior faces past the per-chunk limit moves to the ray volume.
        var stepped = new bool[4096];
        for (int i = 0; i < 4096; i++) stepped[i] = (i >> 8) < 8 || ((i >> 4) & 15) >= 8;
        BakedBlockShape stairs = BakedBlockShape.For(stepped, null, null);
        var many = Enumerable.Range(0, 16000).Select(_ => new BakedPlacement(0, 0, 0, 0, stairs, null)).ToList();
        mesh.Clear(); ray.Clear();
        BakedChunkMesher.Split(many, mesh, ray);
        if (stairs.DetailQuadCount < 2 || ray.Count == 0 || mesh.Count + ray.Count != many.Count ||
            mesh.Count * stairs.DetailQuadCount > BakedChunkMesher.MaxInteriorQuads)
            throw new InvalidOperationException("The meshed interior faces must stay within the per-chunk limit.");
    }

    public static void RunAll()
    {
        VerifyShapePreservesGeometryAndMaterials();
        VerifyFaceCullingSetting();
        VerifyPartialCustomNeighborsPreserveExposedGeometry();
        VerifyPartialNeighborsDoNotHideCustomBlockDetail();
        VerifyCoplanarInteriorFacesMergeAcrossPlacements();
        VerifyParallelBuildScratchIsolation();
        VerifyRaySplit();
        VerifyCoarseRayFallbackRemainsDrawable();

        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(shapeData, null, null);
        var placement = new BakedPlacement(3, 4, 5, 12, shape, null);
        var vertices = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(
            [placement],
            static (_, _, _) => false,
            static (_, _, _) => null,
            static (_, _, _, _) => 7,
            false,
            0, 0, 0,
            vertices, CancellationToken.None);

        if (vertices.Count != shape.Quads.Length * 4 || shape.DetailQuadCount == 0)
            throw new InvalidOperationException("A meshed custom block needs its outer and interior faces.");
        foreach (PackedVoxelVertex vertex in vertices)
        {
            if (vertex.Layer < 12 || vertex.Layer > 14)
                throw new InvalidOperationException("Custom-block faces lost their texture layer.");
            if (vertex.Sunlight != byte.MaxValue || vertex.Reserved != 0)
                throw new InvalidOperationException("Custom-block faces should use neutral sunlight and no per-block light.");
        }
    }
}
