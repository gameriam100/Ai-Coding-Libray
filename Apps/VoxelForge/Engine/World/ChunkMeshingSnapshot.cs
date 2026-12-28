namespace VoxelForge.Engine.World;

public sealed class ChunkMeshingSnapshot
{
    private readonly VoxelChunkSnapshot[] _neighborhood;

    internal ChunkMeshingSnapshot(ChunkCoordinate center, VoxelChunkSnapshot[] neighborhood)
    {
        if (neighborhood.Length != 27)
            throw new ArgumentException("A chunk mesh snapshot must contain its center and 26 neighbor slots.", nameof(neighborhood));

        Center = neighborhood.Single(snapshot => snapshot.Coordinate == center);
        _neighborhood = neighborhood;
    }

    public VoxelChunkSnapshot Center { get; }
    public IReadOnlyList<VoxelChunkSnapshot> Neighborhood => Array.AsReadOnly(_neighborhood);
    public IReadOnlyList<ChunkRevision> SourceRevisions =>
        Array.AsReadOnly(_neighborhood.Select(snapshot =>
            new ChunkRevision(snapshot.Coordinate, snapshot.Revision)).ToArray());

    public bool TryGetNeighbor(int offsetX, int offsetY, int offsetZ, out VoxelChunkSnapshot? snapshot)
    {
        if (offsetX is < -1 or > 1 || offsetY is < -1 or > 1 || offsetZ is < -1 or > 1 ||
            (offsetX == 0 && offsetY == 0 && offsetZ == 0))
            throw new ArgumentOutOfRangeException(nameof(offsetX));

        ChunkCoordinate wanted = new(
            checked(Center.Coordinate.X + offsetX),
            checked(Center.Coordinate.Y + offsetY),
            checked(Center.Coordinate.Z + offsetZ));
        snapshot = _neighborhood.FirstOrDefault(item => item.Coordinate == wanted);
        return snapshot is not null && snapshot.HasData;
    }
}
