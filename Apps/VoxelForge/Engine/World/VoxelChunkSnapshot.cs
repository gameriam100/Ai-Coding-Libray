namespace VoxelForge.Native.Engine.World;

public readonly record struct ChunkRevision(ChunkCoordinate Coordinate, long Revision);

public sealed class VoxelChunkSnapshot
{
    private readonly ushort[] _voxels;

    internal VoxelChunkSnapshot(ChunkCoordinate coordinate, long revision, ushort[] voxels, bool hasData)
    {
        if (voxels.Length != WorldCoordinates.VoxelsPerChunk)
            throw new ArgumentException("A chunk snapshot must contain exactly 4096 voxel values.", nameof(voxels));

        Coordinate = coordinate;
        Revision = revision;
        _voxels = voxels;
        HasData = hasData;
    }

    public ChunkCoordinate Coordinate { get; }
    public long Revision { get; }
    public bool HasData { get; }
    public ReadOnlyMemory<ushort> Voxels => _voxels;

    public ushort GetVoxel(int localX, int localY, int localZ)
    {
        ValidateLocal(localX, nameof(localX));
        ValidateLocal(localY, nameof(localY));
        ValidateLocal(localZ, nameof(localZ));
        int index = localX + WorldCoordinates.ChunkEdge *
            (localZ + WorldCoordinates.ChunkEdge * localY);
        return _voxels[index];
    }

    public ushort[] CopyVoxels() => (ushort[])_voxels.Clone();

    private static void ValidateLocal(int value, string name)
    {
        if ((uint)value >= WorldCoordinates.ChunkEdge)
            throw new ArgumentOutOfRangeException(name);
    }
}
