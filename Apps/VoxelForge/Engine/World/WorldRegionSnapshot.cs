namespace VoxelForge.Engine.World;

public readonly record struct WorldRegionCoordinate(int X, int Y, int Z)
{
    public const int ChunksPerEdge = 2;
    public const int ChunkCount = ChunksPerEdge * ChunksPerEdge * ChunksPerEdge;

    public static WorldRegionCoordinate FromChunk(ChunkCoordinate chunk) => new(
        WorldCoordinates.FloorDiv(chunk.X, ChunksPerEdge),
        WorldCoordinates.FloorDiv(chunk.Y, ChunksPerEdge),
        WorldCoordinates.FloorDiv(chunk.Z, ChunksPerEdge));

    public IEnumerable<ChunkCoordinate> EnumerateChunks()
    {
        int startX = checked(X * ChunksPerEdge);
        int startY = checked(Y * ChunksPerEdge);
        int startZ = checked(Z * ChunksPerEdge);
        for (int y = 0; y < ChunksPerEdge; y++)
        for (int z = 0; z < ChunksPerEdge; z++)
        for (int x = 0; x < ChunksPerEdge; x++)
            yield return new ChunkCoordinate(startX + x, startY + y, startZ + z);
    }
}

public readonly record struct RegionRevision(WorldRegionCoordinate Coordinate, long Revision);

public sealed class WorldRegionSnapshot
{
    private readonly VoxelChunkSnapshot[] _chunks;

    internal WorldRegionSnapshot(
        WorldRegionCoordinate coordinate,
        long revision,
        VoxelChunkSnapshot[] chunks)
    {
        if (chunks.Length > WorldRegionCoordinate.ChunkCount)
            throw new ArgumentOutOfRangeException(nameof(chunks));

        Coordinate = coordinate;
        Revision = revision;
        _chunks = chunks;
    }

    public WorldRegionCoordinate Coordinate { get; }
    public long Revision { get; }
    public IReadOnlyList<VoxelChunkSnapshot> Chunks => Array.AsReadOnly(_chunks);
    public bool HasData => _chunks.Any(chunk => chunk.HasData);
    public int MaterializedChunkCount => _chunks.Length;
    public IReadOnlyList<ChunkRevision> SourceRevisions =>
        Array.AsReadOnly(_chunks.Select(chunk => new ChunkRevision(chunk.Coordinate, chunk.Revision)).ToArray());
}
