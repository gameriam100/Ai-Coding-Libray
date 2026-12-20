namespace VoxelForge.Native;

internal sealed record IndexedChunkMesh(PackedVoxelVertex[] Vertices, uint[] Indices)
{
    public static IndexedChunkMesh Empty { get; } = new(Array.Empty<PackedVoxelVertex>(), Array.Empty<uint>());
    public bool IsEmpty => Indices.Length == 0;
    public int VertexCount => Vertices.Length;
    public int IndexCount => Indices.Length;
    public long UploadBytes => (long)Vertices.Length * PackedVoxelVertexBuilder.Stride + (long)Indices.Length * sizeof(uint);
}

internal static class IndexedChunkMeshBuilder
{
    public const int FloatsPerVertex = 11;
    private const int VerticesPerQuad = 4;
    private const int TriangleVerticesPerQuad = 6;
    private const int IndicesPerQuad = 6;
    private const int TriangleFloatsPerQuad = TriangleVerticesPerQuad * FloatsPerVertex;
    private const int IndexedFloatsPerQuad = VerticesPerQuad * FloatsPerVertex;

    public static IndexedChunkMesh Build(float[] blockTriangleVertices, float[] microTriangleVertices,
        CancellationToken cancellationToken, int regionOffsetX = 0, int regionOffsetY = 0, int regionOffsetZ = 0)
    {
        ArgumentNullException.ThrowIfNull(blockTriangleVertices);
        ArgumentNullException.ThrowIfNull(microTriangleVertices);

        cancellationToken.ThrowIfCancellationRequested();
        int blockQuads = GetQuadCount(blockTriangleVertices);
        int microQuads = GetQuadCount(microTriangleVertices);
        int totalQuads = checked(blockQuads + microQuads);
        if (totalQuads == 0) return IndexedChunkMesh.Empty;

        float[] vertices = new float[checked(totalQuads * IndexedFloatsPerQuad)];
        uint[] indices = new uint[checked(totalQuads * IndicesPerQuad)];

        CopyQuads(blockTriangleVertices, 0, vertices, indices, cancellationToken);
        CopyQuads(microTriangleVertices, blockQuads, vertices, indices, cancellationToken);
        PackedVoxelVertex[] packedVertices = PackedVoxelVertexBuilder.Build(
            vertices, regionOffsetX, regionOffsetY, regionOffsetZ, cancellationToken);
        return new IndexedChunkMesh(packedVertices, indices);
    }

    private static int GetQuadCount(float[] triangleVertices)
    {
        if (triangleVertices.Length % TriangleFloatsPerQuad != 0)
            throw new ArgumentException("Chunk triangle data must contain complete six-vertex quads.", nameof(triangleVertices));
        return triangleVertices.Length / TriangleFloatsPerQuad;
    }

    private static void CopyQuads(float[] source, int firstOutputQuad, float[] vertices, uint[] indices,
        CancellationToken cancellationToken)
    {
        int quadCount = source.Length / TriangleFloatsPerQuad;
        for (int quad = 0; quad < quadCount; quad++)
        {
            if ((quad & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();

            int sourceOffset = quad * TriangleFloatsPerQuad;
            int outputQuad = firstOutputQuad + quad;
            int vertexOffset = outputQuad * IndexedFloatsPerQuad;

            Array.Copy(source, sourceOffset, vertices, vertexOffset, 3 * FloatsPerVertex);
            Array.Copy(source, sourceOffset + 5 * FloatsPerVertex,
                vertices, vertexOffset + 3 * FloatsPerVertex, FloatsPerVertex);

            uint firstVertex = checked((uint)(outputQuad * VerticesPerQuad));
            int indexOffset = outputQuad * IndicesPerQuad;
            indices[indexOffset] = firstVertex;
            indices[indexOffset + 1] = firstVertex + 1u;
            indices[indexOffset + 2] = firstVertex + 2u;
            indices[indexOffset + 3] = firstVertex;
            indices[indexOffset + 4] = firstVertex + 2u;
            indices[indexOffset + 5] = firstVertex + 3u;
        }
    }
}
