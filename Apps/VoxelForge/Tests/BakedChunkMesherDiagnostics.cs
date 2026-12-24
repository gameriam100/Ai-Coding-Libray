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
            culled, new List<PackedVoxelVertex>(), CancellationToken.None);

        var unculled = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(placements, static (_, _, _) => false, ShapeAt,
            static (_, _, _, _) => 7, false, 0, 0, 0,
            unculled, new List<PackedVoxelVertex>(), CancellationToken.None);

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

        var culledOuter = new List<PackedVoxelVertex>();
        var culledDetail = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(placements, (x, y, z) => ShapeAt(x, y, z) is not null,
            ShapeAt, static (_, _, _, _) => 7, true, 0, 0, 0,
            culledOuter, culledDetail, CancellationToken.None);

        var fullOuter = new List<PackedVoxelVertex>();
        var fullDetail = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(placements, (x, y, z) => ShapeAt(x, y, z) is not null,
            ShapeAt, static (_, _, _, _) => 7, false, 0, 0, 0,
            fullOuter, fullDetail, CancellationToken.None);

        if (culledOuter.Count != fullOuter.Count || culledDetail.Count != fullDetail.Count)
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

        var outer = new List<PackedVoxelVertex>();
        var detail = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(
            [new BakedPlacement(1, 1, 1, 0, center, null)],
            (x, y, z) => ShapeAt(x, y, z) is not null,
            ShapeAt, static (_, _, _, _) => 7, true, 0, 0, 0,
            outer, detail, CancellationToken.None);

        if (detail.Count != center.DetailQuadCount * 4)
            throw new InvalidOperationException(
                "Interior geometry must remain visible when neighboring custom blocks only partially cover their faces.");
    }

    public static void RunAll()
    {
        VerifyShapePreservesGeometryAndMaterials();
        VerifyFaceCullingSetting();
        VerifyPartialCustomNeighborsPreserveExposedGeometry();
        VerifyPartialNeighborsDoNotHideCustomBlockDetail();

        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(shapeData, null, null);
        var placement = new BakedPlacement(3, 4, 5, 12, shape, null);
        var baseVertices = new List<PackedVoxelVertex>();
        var detailVertices = new List<PackedVoxelVertex>();

        int baseQuadCount = BakedChunkMesher.Build(
            [placement],
            static (_, _, _) => false,
            static (_, _, _) => null,
            static (_, _, _, _) => 7,
            false,
            0, 0, 0,
            baseVertices, detailVertices, CancellationToken.None);

        int expectedOuterQuads = shape.Quads.Count(quad => quad.OnEdge);
        int expectedDetailQuads = shape.DetailQuadCount;
        if (baseQuadCount != expectedOuterQuads || baseVertices.Count != expectedOuterQuads * 4)
            throw new InvalidOperationException("Custom block outer faces were not kept in the always-visible chunk mesh range.");
        if (detailVertices.Count != expectedDetailQuads * 4 || expectedDetailQuads == 0)
            throw new InvalidOperationException("Custom block interior microvoxel geometry was not combined into the chunk detail mesh.");

        foreach (PackedVoxelVertex vertex in baseVertices)
        {
            if (vertex.Sunlight != byte.MaxValue || vertex.Reserved != 0)
                throw new InvalidOperationException("Custom-block outer faces should use neutral sunlight and no per-block light.");
        }
        foreach (PackedVoxelVertex vertex in detailVertices)
        {
            if (vertex.Layer < 12 || vertex.Layer > 14)
                throw new InvalidOperationException("Combined custom-block detail lost its face texture layer.");
            if (vertex.Sunlight != byte.MaxValue || vertex.Reserved != 0)
                throw new InvalidOperationException("Custom-block detail should use the simplified lighting payload.");
        }
    }
}
