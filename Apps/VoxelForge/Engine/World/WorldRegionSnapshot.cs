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

    public IEnumerable<ChunkCoordinate> EnumerateBoundaryChunks()
    {
        int startX = checked(X * ChunksPerEdge);
        int startY = checked(Y * ChunksPerEdge);
        int startZ = checked(Z * ChunksPerEdge);
        int endX = startX + ChunksPerEdge - 1;
        int endY = startY + ChunksPerEdge - 1;
        int endZ = startZ + ChunksPerEdge - 1;

        for (int y = startY; y <= endY; y++)
        for (int z = startZ; z <= endZ; z++)
        {
            yield return new ChunkCoordinate(startX - 1, y, z);
            yield return new ChunkCoordinate(endX + 1, y, z);
        }

        for (int x = startX; x <= endX; x++)
        for (int z = startZ; z <= endZ; z++)
        {
            yield return new ChunkCoordinate(x, startY - 1, z);
            yield return new ChunkCoordinate(x, endY + 1, z);
        }

        for (int x = startX; x <= endX; x++)
        for (int y = startY; y <= endY; y++)
        {
            yield return new ChunkCoordinate(x, y, startZ - 1);
            yield return new ChunkCoordinate(x, y, endZ + 1);
        }
    }
}

public readonly record struct RegionRevision(WorldRegionCoordinate Coordinate, long Revision);

public sealed class WorldRegionSnapshot
{
    private readonly VoxelChunkSnapshot[] _chunks;
    private readonly VoxelChunkSnapshot[] _boundaryChunks;
    private readonly ChunkRevision[] _sourceRevisions;

    internal WorldRegionSnapshot(
        WorldRegionCoordinate coordinate,
        long revision,
        VoxelChunkSnapshot[] chunks,
        VoxelChunkSnapshot[] boundaryChunks)
    {
        if (chunks.Length != WorldRegionCoordinate.ChunkCount)
            throw new ArgumentOutOfRangeException(nameof(chunks));
        if (boundaryChunks.Length != 24)
            throw new ArgumentOutOfRangeException(nameof(boundaryChunks));

        Coordinate = coordinate;
        Revision = revision;
        _chunks = chunks;
        _boundaryChunks = boundaryChunks;
        _sourceRevisions = chunks.Concat(boundaryChunks)
            .Select(snapshot => new ChunkRevision(snapshot.Coordinate, snapshot.Revision))
            .ToArray();
    }

    public WorldRegionCoordinate Coordinate { get; }
    public long Revision { get; }
    public IReadOnlyList<VoxelChunkSnapshot> Chunks => Array.AsReadOnly(_chunks);
    public IReadOnlyList<VoxelChunkSnapshot> BoundaryChunks => Array.AsReadOnly(_boundaryChunks);
    public bool HasData => _chunks.Any(chunk => chunk.HasData);
    public int MaterializedChunkCount => _chunks.Count(chunk => chunk.HasData);
    public IReadOnlyList<ChunkRevision> SourceRevisions => Array.AsReadOnly(_sourceRevisions);
}
