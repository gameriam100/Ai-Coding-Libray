namespace VoxelForge.Native;

internal static class IndexedChunkMeshDiagnostics
{
    public static void RunAll()
    {
        VerifyIndexedGeometryMatchesTriangleStream();
        VerifyEmptyMesh();
        VerifyPackedListBuilder();
        VerifyRayOnlyChunkMesh();
        VerifyFarFallbackAndRayOnlyClassification();
        VerifyIncompleteQuadIsRejected();
        VerifyUInt32IndexRange();
        VerifySharedQuadIndexLimit();
    }

    private static void VerifyIndexedGeometryMatchesTriangleStream()
    {
        float[] blockTriangles = CreateTriangleStream(2, 0);
        float[] microTriangles = CreateTriangleStream(1, 10);
        float[] originalTriangles = blockTriangles.Concat(microTriangles).ToArray();

        IndexedChunkMesh mesh = IndexedChunkMeshBuilder.Build(
            blockTriangles, microTriangles, CancellationToken.None);

        const int floatsPerVertex = IndexedChunkMeshBuilder.FloatsPerVertex;
        const int quadCount = 3;
        if (mesh.VertexCount != quadCount * 4 || mesh.IndexCount != quadCount * 6)
            throw new InvalidOperationException("Packed indexed mesh vertex or index count is incorrect.");

        int expectedIndices = 0;
        for (int quad = 0; quad < quadCount; quad++)
        {
            uint first = (uint)(quad * 4);
            uint[] expected = [first, first + 1u, first + 2u, first, first + 2u, first + 3u];
            for (int i = 0; i < expected.Length; i++)
            {
                if (IndexedChunkMeshBuilder.GetSharedQuadIndex(expectedIndices++) != expected[i])
                    throw new InvalidOperationException("Indexed mesh triangle winding or index order changed.");
            }
        }

        for (int sourceVertex = 0; sourceVertex < mesh.IndexCount; sourceVertex++)
        {
            PackedVoxelVertex packed = mesh.Vertices[checked((int)IndexedChunkMeshBuilder.GetSharedQuadIndex(sourceVertex))];
            int sourceOffset = sourceVertex * floatsPerVertex;
            float[] expected = originalTriangles.AsSpan(sourceOffset, floatsPerVertex).ToArray();
            VerifyPackedVertex(packed, expected);
        }
    }

    private static void VerifyPackedVertex(PackedVoxelVertex packed, float[] expected)
    {
        const float positionTolerance = PackedVoxelVertexBuilder.RegionSize / ushort.MaxValue;
        const float uvTolerance = 16f / ushort.MaxValue;
        const float normalizedTolerance = 1f / byte.MaxValue + 0.00001f;

        if (Math.Abs(PackedVoxelVertexBuilder.DecodePosition(packed.X) - expected[0]) > positionTolerance ||
            Math.Abs(PackedVoxelVertexBuilder.DecodePosition(packed.Y) - expected[1]) > positionTolerance ||
            Math.Abs(PackedVoxelVertexBuilder.DecodePosition(packed.Z) - expected[2]) > positionTolerance)
            throw new InvalidOperationException("Packed vertex position exceeded its quantization tolerance.");

        byte expectedNormal = expected[4] > 0.5f ? (byte)0 :
            expected[4] < -0.5f ? (byte)1 :
            expected[3] > 0.5f ? (byte)2 :
            expected[3] < -0.5f ? (byte)3 :
            expected[5] > 0.5f ? (byte)4 : (byte)5;
        if (packed.Normal != expectedNormal)
            throw new InvalidOperationException("Packed vertex normal changed.");

        if (Math.Abs(PackedVoxelVertexBuilder.DecodeUv(packed.U) - expected[6]) > uvTolerance ||
            Math.Abs(PackedVoxelVertexBuilder.DecodeUv(packed.V) - expected[7]) > uvTolerance)
            throw new InvalidOperationException("Packed vertex UV exceeded its quantization tolerance.");
        if (packed.Layer != (ushort)Math.Round(expected[8]))
            throw new InvalidOperationException("Packed vertex texture layer changed.");
        if (Math.Abs(PackedVoxelVertexBuilder.DecodeNormalized8(packed.AmbientOcclusion) - expected[9]) > normalizedTolerance ||
            Math.Abs(PackedVoxelVertexBuilder.DecodeNormalized8(packed.Sunlight) - expected[10]) > normalizedTolerance)
            throw new InvalidOperationException("Packed vertex lighting exceeded its quantization tolerance.");
    }

    private static void VerifyEmptyMesh()
    {
        IndexedChunkMesh mesh = IndexedChunkMeshBuilder.Build(
            Array.Empty<float>(), Array.Empty<float>(), CancellationToken.None);
        if (!mesh.IsEmpty || mesh.VertexCount != 0 || mesh.IndexCount != 0)
            throw new InvalidOperationException("Empty chunk mesh was not rejected.");
    }

    private static void VerifyPackedListBuilder()
    {
        var vertices = new List<PackedVoxelVertex>
        {
            new() { X = 1 }, new() { X = 2 }, new() { X = 3 }, new() { X = 4 }
        };
        IndexedChunkMesh mesh = IndexedChunkMeshBuilder.BuildPacked(vertices, CancellationToken.None);
        if (mesh.VertexCount != 4 || mesh.IndexCount != 6 ||
            mesh.Vertices[3].X != 4 || IndexedChunkMeshBuilder.GetSharedQuadIndex(5) != 3)
            throw new InvalidOperationException("Shared packed-list mesh output was incorrect.");
    }

    private static void VerifyRayOnlyChunkMesh()
    {
        var layers = new ushort[RayShapeData.VoxelCount];
        layers[0] = 1;
        var assembler = new RayChunkAssembler();
        assembler.Add(0, 0, 0, RayShapeEntry.From(layers)!);
        RayChunkVolume volume = assembler.Build(static (_, _, _) => false)!;
        IndexedChunkMesh mesh = IndexedChunkMesh.Empty with { Ray = volume };

        if (mesh.VertexCount != 0 || mesh.IndexCount != 0 || mesh.IsEmpty ||
            mesh.UploadBytes != 4096 * 4 + 512)
            throw new InvalidOperationException("Ray-only chunks must remain resident without allocating triangle vertices.");
    }

    private static void VerifyFarFallbackAndRayOnlyClassification()
    {
        var layers = new ushort[RayShapeData.VoxelCount];
        layers[7] = 1;
        var assembler = new RayChunkAssembler();
        assembler.Add(1, 2, 3, RayShapeEntry.From(layers)!);
        RayChunkVolume ray = assembler.Build(static (_, _, _) => false)!;
        IndexedChunkMesh mesh = IndexedChunkMesh.Empty with { Ray = ray, FarOnly = true };

        if (mesh.IsEmpty || !mesh.FarOnly || mesh.Ray is null ||
            mesh.Ray.Cells.Count(cell => cell != 0) != 1 ||
            mesh.Ray.Shapes.Length != 1 || mesh.Ray.Boxes.Length == 0)
            throw new InvalidOperationException("Ray-only fallback mesh lost its ray payload or was misclassified as empty.");
        if (mesh.FreeToUpload)
            throw new InvalidOperationException("A ray-only fallback must not use the zero-payload upload fast path.");
    }

    private static void VerifyIncompleteQuadIsRejected()
    {
        bool rejected = false;
        try
        {
            IndexedChunkMeshBuilder.Build([1f], Array.Empty<float>(), CancellationToken.None);
        }
        catch (ArgumentException)
        {
            rejected = true;
        }
        if (!rejected)
            throw new InvalidOperationException("Incomplete triangle data was accepted as a chunk mesh.");
    }

    private static void VerifyUInt32IndexRange()
    {
        const int quadCount = 16_385;
        float[] source = CreateTriangleStream(quadCount, 0);
        IndexedChunkMesh mesh = IndexedChunkMeshBuilder.Build(source, Array.Empty<float>(), CancellationToken.None);
        if (mesh.VertexCount != quadCount * 4 || IndexedChunkMeshBuilder.GetSharedQuadIndex(mesh.IndexCount - 1) <= ushort.MaxValue)
            throw new InvalidOperationException("Chunk mesh index range was truncated to 16-bit values.");
    }

    private static void VerifySharedQuadIndexLimit()
    {
        if (IndexedChunkMeshBuilder.GetSharedQuadIndex(IndexedChunkMeshBuilder.MaxQuadsPerChunk * 6 - 1) !=
            IndexedChunkMeshBuilder.MaxQuadsPerChunk * 4u - 1u)
            throw new InvalidOperationException("Shared quad index pattern does not cover the configured maximum.");
        bool rejected = false;
        try
        {
            var vertices = new List<PackedVoxelVertex>(
                checked((IndexedChunkMeshBuilder.MaxQuadsPerChunk + 1) * 4));
            for (int i = 0; i < (IndexedChunkMeshBuilder.MaxQuadsPerChunk + 1) * 4; i++)
                vertices.Add(default);
            IndexedChunkMeshBuilder.BuildPacked(vertices, CancellationToken.None);
        }
        catch (InvalidOperationException) { rejected = true; }
        if (!rejected)
            throw new InvalidOperationException("Chunk mesh exceeded the shared index buffer quad limit.");
    }

    private static float[] CreateTriangleStream(int quadCount, int baseX)
    {
        const int floatsPerVertex = IndexedChunkMeshBuilder.FloatsPerVertex;
        int[] triangleOrder = [0, 1, 2, 0, 2, 3];
        float[] source = new float[quadCount * 6 * floatsPerVertex];
        for (int quad = 0; quad < quadCount; quad++)
        {
            float[][] corners = new float[4][];
            int x = (quad % 8) * 2;
            int y = (quad / 8 % 8) * 2;
            int z = 1 + quad % 8;
            for (int corner = 0; corner < corners.Length; corner++)
            {
                float cornerX = corner is 2 or 3 ? 1f : 0f;
                float cornerY = corner is 1 or 2 ? 1f : 0f;
                corners[corner] =
                [
                    baseX + x + cornerX,
                    y + cornerY,
                    z,
                    0f, 0f, 1f,
                    cornerX, cornerY,
                    10 + quad % 8,
                    0.6f + corner * 0.1f,
                    0.4f + (quad % 4) * 0.1f
                ];
            }

            for (int vertex = 0; vertex < triangleOrder.Length; vertex++)
                Array.Copy(corners[triangleOrder[vertex]], 0, source,
                    (quad * 6 + vertex) * floatsPerVertex, floatsPerVertex);
        }
        return source;
    }
}
