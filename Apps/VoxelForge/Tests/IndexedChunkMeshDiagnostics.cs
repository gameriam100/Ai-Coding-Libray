namespace VoxelForge.Native;

internal static class IndexedChunkMeshDiagnostics
{
    public static void RunAll()
    {
        VerifyIndexedGeometryMatchesTriangleStream();
        VerifyEmptyMesh();
        VerifyIncompleteQuadIsRejected();
        VerifyUInt32IndexRange();
    }

    private static void VerifyIndexedGeometryMatchesTriangleStream()
    {
        float[] blockTriangles = CreateTriangleStream(2, 0);
        float[] microTriangles = CreateTriangleStream(1, 1000);
        float[] originalTriangles = blockTriangles.Concat(microTriangles).ToArray();

        IndexedChunkMesh mesh = IndexedChunkMeshBuilder.Build(
            blockTriangles, microTriangles, CancellationToken.None);

        const int floatsPerVertex = IndexedChunkMeshBuilder.FloatsPerVertex;
        const int quadCount = 3;
        if (mesh.VertexCount != quadCount * 4 || mesh.IndexCount != quadCount * 6)
            throw new InvalidOperationException("Indexed mesh vertex or index count is incorrect.");

        int expectedIndices = 0;
        for (int quad = 0; quad < quadCount; quad++)
        {
            uint first = (uint)(quad * 4);
            uint[] expected = [first, first + 1u, first + 2u, first, first + 2u, first + 3u];
            for (int i = 0; i < expected.Length; i++)
            {
                if (mesh.Indices[expectedIndices++] != expected[i])
                    throw new InvalidOperationException("Indexed mesh triangle winding or index order changed.");
            }
        }

        int sourceVertex = 0;
        for (int index = 0; index < mesh.IndexCount; index++)
        {
            int indexedVertexOffset = checked((int)mesh.Indices[index]) * floatsPerVertex;
            int sourceVertexOffset = sourceVertex++ * floatsPerVertex;
            for (int attribute = 0; attribute < floatsPerVertex; attribute++)
            {
                if (BitConverter.SingleToInt32Bits(mesh.Vertices[indexedVertexOffset + attribute]) !=
                    BitConverter.SingleToInt32Bits(originalTriangles[sourceVertexOffset + attribute]))
                    throw new InvalidOperationException("Indexed mesh changed source vertex attributes.");
            }
        }
    }

    private static void VerifyEmptyMesh()
    {
        IndexedChunkMesh mesh = IndexedChunkMeshBuilder.Build(
            Array.Empty<float>(), Array.Empty<float>(), CancellationToken.None);
        if (!mesh.IsEmpty || mesh.VertexCount != 0 || mesh.IndexCount != 0)
            throw new InvalidOperationException("Empty chunk mesh was not rejected.");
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
        float[] source = new float[quadCount * 6 * IndexedChunkMeshBuilder.FloatsPerVertex];
        IndexedChunkMesh mesh = IndexedChunkMeshBuilder.Build(source, Array.Empty<float>(), CancellationToken.None);
        if (mesh.VertexCount != quadCount * 4 || mesh.Indices[^1] <= ushort.MaxValue)
            throw new InvalidOperationException("Chunk mesh index range was truncated to 16-bit values.");
    }

    private static float[] CreateTriangleStream(int quadCount, int baseValue)
    {
        const int floatsPerVertex = IndexedChunkMeshBuilder.FloatsPerVertex;
        int[] triangleOrder = [0, 1, 2, 0, 2, 3];
        float[] source = new float[quadCount * 6 * floatsPerVertex];
        for (int quad = 0; quad < quadCount; quad++)
        {
            float[][] corners = new float[4][];
            for (int corner = 0; corner < corners.Length; corner++)
            {
                corners[corner] = new float[floatsPerVertex];
                for (int attribute = 0; attribute < floatsPerVertex; attribute++)
                    corners[corner][attribute] = baseValue + quad * 100 + corner * 10 + attribute * 0.25f;
            }

            for (int vertex = 0; vertex < triangleOrder.Length; vertex++)
                Array.Copy(corners[triangleOrder[vertex]], 0, source,
                    (quad * 6 + vertex) * floatsPerVertex, floatsPerVertex);
        }
        return source;
    }
}
