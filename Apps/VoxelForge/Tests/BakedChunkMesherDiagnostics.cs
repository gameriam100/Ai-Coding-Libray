namespace VoxelForge.Native;

internal static class BakedChunkMesherDiagnostics
{
    public static void RunAll()
    {
        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(shapeData, null, null);
        var placement = new BakedPlacement(3, 4, 5, 12, 0, shape, null);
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

        foreach (PackedVoxelVertex vertex in detailVertices)
        {
            if (vertex.Layer < 12 || vertex.Layer > 14)
                throw new InvalidOperationException("Combined custom-block detail lost its face texture layer.");
        }
    }
}
