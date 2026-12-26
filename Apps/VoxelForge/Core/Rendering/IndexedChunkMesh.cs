namespace VoxelForge.Native;


// One shared shape mesh plus 4 floats (x, y, z, layer) per placed block.
internal sealed record DetailBatch(PackedVoxelVertex[] Mesh, float[] Instances);

internal sealed record IndexedChunkMesh(PackedVoxelVertex[] Vertices, int QuadCount)
{
    public static IndexedChunkMesh Empty { get; } = new(Array.Empty<PackedVoxelVertex>(), 0);
    public bool IsEmpty => QuadCount == 0 && !HasRayVoxelData && !HasDetails;
    /// <summary>RG8 18^3 light volume; null means full skylight and no block light.</summary>
    public byte[]? Light { get; init; }
    /// <summary>Face pairs joined through this chunk, kept even when it has no faces.</summary>
    public ushort Connectivity { get; init; } = ChunkVisibilityGraph.AllConnected;
    public DetailBatch[] Details { get; init; } = Array.Empty<DetailBatch>();
    public bool HasDetails => Details.Length > 0;
    public RayVoxelChunkData RayVoxelData { get; init; } = RayVoxelChunkData.Empty;
    public bool HasRayVoxelData => !RayVoxelData.IsEmpty;
    // The base-block range is a valid distant LOD; microvoxel quads follow it.
    private int? _baseQuadCount;
    public int BaseQuadCount
    {
        get => _baseQuadCount ?? QuadCount;
        init => _baseQuadCount = value;
    }
    public int VertexCount => Vertices.Length;
    public int IndexCount => checked(QuadCount * 6);
    public int BaseIndexCount => checked(BaseQuadCount * 6);
    public long UploadBytes => checked((long)Vertices.Length * PackedVoxelVertexBuilder.Stride +
        (Light?.Length ?? 0) + RayVoxelData.UploadBytes + Details.Sum(d => (long)d.Instances.Length * sizeof(float)));
}

internal static class IndexedChunkMeshBuilder
{
    public const int FloatsPerVertex = 11;
    public const int MaxQuadsPerChunk = 262_144;
    private const int VerticesPerQuad = 4;
    private const int TriangleVerticesPerQuad = 6;
    private const int TriangleFloatsPerQuad = TriangleVerticesPerQuad * FloatsPerVertex;

    // All chunks use this exact six-index pattern per quad. The renderer owns one
    // shared GPU index buffer; only vertex data is generated and uploaded per chunk.
    public static uint GetSharedQuadIndex(int index)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        int quad = index / 6;
        int vertexInQuad = (index % 6) switch
        {
            0 => 0, 1 => 1, 2 => 2, 3 => 0, 4 => 2, _ => 3
        };
        return checked((uint)(quad * 4 + vertexInQuad));
    }

    public static IndexedChunkMesh BuildPacked(List<PackedVoxelVertex> packedVertices,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(packedVertices);
        if ((packedVertices.Count & 3) != 0)
            throw new ArgumentException("Packed chunk data must contain complete four-vertex quads.");
        return BuildPacked(packedVertices, packedVertices.Count / VerticesPerQuad, cancellationToken);
    }

    public static IndexedChunkMesh BuildPacked(List<PackedVoxelVertex> packedVertices,
        int baseQuadCount, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(packedVertices);
        cancellationToken.ThrowIfCancellationRequested();

        int totalVertices = packedVertices.Count;
        if (totalVertices == 0)
        {
            if (baseQuadCount != 0) throw new ArgumentOutOfRangeException(nameof(baseQuadCount));
            return IndexedChunkMesh.Empty;
        }
        if ((totalVertices & 3) != 0)
            throw new ArgumentException("Packed chunk data must contain complete four-vertex quads.");

        int totalQuads = totalVertices / VerticesPerQuad;
        if (baseQuadCount < 0 || baseQuadCount > totalQuads)
            throw new ArgumentOutOfRangeException(nameof(baseQuadCount));
        ValidateQuadLimit(totalQuads);
        // The mesh takes ownership of this one final vertex array.
        return new IndexedChunkMesh(packedVertices.ToArray(), totalQuads)
        {
            BaseQuadCount = baseQuadCount
        };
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
        ValidateQuadLimit(totalQuads);

        PackedVoxelVertex[] vertices = new PackedVoxelVertex[checked(totalQuads * VerticesPerQuad)];
        CopyQuads(blockTriangleVertices, 0, vertices, cancellationToken,
            regionOffsetX, regionOffsetY, regionOffsetZ);
        CopyQuads(microTriangleVertices, blockQuads, vertices, cancellationToken,
            regionOffsetX, regionOffsetY, regionOffsetZ);
        return new IndexedChunkMesh(vertices, totalQuads) { BaseQuadCount = blockQuads };
    }

    private static void ValidateQuadLimit(int quadCount)
    {
        if (quadCount > MaxQuadsPerChunk)
            throw new InvalidOperationException($"Chunk mesh exceeds the {MaxQuadsPerChunk:N0}-quad GPU index-buffer limit.");
    }

    private static int GetQuadCount(float[] triangleVertices)
    {
        if (triangleVertices.Length % TriangleFloatsPerQuad != 0)
            throw new ArgumentException("Chunk triangle data must contain complete six-vertex quads.", nameof(triangleVertices));
        return triangleVertices.Length / TriangleFloatsPerQuad;
    }

    private static void CopyQuads(float[] source, int firstOutputQuad, PackedVoxelVertex[] vertices,
        CancellationToken cancellationToken, int regionOffsetX, int regionOffsetY, int regionOffsetZ)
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
        }
    }
}
