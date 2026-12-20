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

    public static IndexedChunkMesh BuildPacked(PackedVoxelVertex[] blockVertices,
        PackedVoxelVertex[] microVertices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blockVertices);
        ArgumentNullException.ThrowIfNull(microVertices);
        cancellationToken.ThrowIfCancellationRequested();

        int totalVertices = checked(blockVertices.Length + microVertices.Length);
        if (totalVertices == 0) return IndexedChunkMesh.Empty;
        if ((totalVertices & 3) != 0)
            throw new ArgumentException("Packed chunk data must contain complete four-vertex quads.");

        int totalQuads = totalVertices / VerticesPerQuad;
        var vertices = new PackedVoxelVertex[totalVertices];
        var indices = new uint[checked(totalQuads * IndicesPerQuad)];
        Array.Copy(blockVertices, 0, vertices, 0, blockVertices.Length);
        Array.Copy(microVertices, 0, vertices, blockVertices.Length, microVertices.Length);

        for (int quad = 0; quad < totalQuads; quad++)
        {
            if ((quad & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            uint first = checked((uint)(quad * VerticesPerQuad));
            int offset = quad * IndicesPerQuad;
            indices[offset] = first;
            indices[offset + 1] = first + 1;
            indices[offset + 2] = first + 2;
            indices[offset + 3] = first;
            indices[offset + 4] = first + 2;
            indices[offset + 5] = first + 3;
        }
        return new IndexedChunkMesh(vertices, indices);
    }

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

        PackedVoxelVertex[] vertices = new PackedVoxelVertex[checked(totalQuads * VerticesPerQuad)];
        uint[] indices = new uint[checked(totalQuads * IndicesPerQuad)];

        CopyQuads(blockTriangleVertices, 0, vertices, indices, cancellationToken,
            regionOffsetX, regionOffsetY, regionOffsetZ);
        CopyQuads(microTriangleVertices, blockQuads, vertices, indices, cancellationToken,
            regionOffsetX, regionOffsetY, regionOffsetZ);
        return new IndexedChunkMesh(vertices, indices);
    }

    private static int GetQuadCount(float[] triangleVertices)
    {
        if (triangleVertices.Length % TriangleFloatsPerQuad != 0)
            throw new ArgumentException("Chunk triangle data must contain complete six-vertex quads.", nameof(triangleVertices));
        return triangleVertices.Length / TriangleFloatsPerQuad;
    }

    private static void CopyQuads(float[] source, int firstOutputQuad, PackedVoxelVertex[] vertices,
        uint[] indices, CancellationToken cancellationToken, int regionOffsetX, int regionOffsetY, int regionOffsetZ)
    {
        int quadCount = source.Length / TriangleFloatsPerQuad;
        for (int quad = 0; quad < quadCount; quad++)
        {
            if ((quad & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();

            int sourceOffset = quad * TriangleFloatsPerQuad;
            int outputQuad = firstOutputQuad + quad;
            int vertexOffset = outputQuad * VerticesPerQuad;
            vertices[vertexOffset] = PackedVoxelVertexBuilder.PackVertex(
                source, sourceOffset, regionOffsetX, regionOffsetY, regionOffsetZ);
            vertices[vertexOffset + 1] = PackedVoxelVertexBuilder.PackVertex(
                source, sourceOffset + FloatsPerVertex, regionOffsetX, regionOffsetY, regionOffsetZ);
            vertices[vertexOffset + 2] = PackedVoxelVertexBuilder.PackVertex(
                source, sourceOffset + 2 * FloatsPerVertex, regionOffsetX, regionOffsetY, regionOffsetZ);
            vertices[vertexOffset + 3] = PackedVoxelVertexBuilder.PackVertex(
                source, sourceOffset + 5 * FloatsPerVertex, regionOffsetX, regionOffsetY, regionOffsetZ);

            uint firstVertex = checked((uint)vertexOffset);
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
