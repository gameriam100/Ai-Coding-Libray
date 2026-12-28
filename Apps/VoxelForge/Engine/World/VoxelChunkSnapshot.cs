namespace VoxelForge.Engine.World;

public readonly record struct ChunkRevision(ChunkCoordinate Coordinate, long Revision);

public sealed class VoxelChunkSnapshot
{
    private readonly VoxelCell[] _cells;
    private readonly CustomShapeDescriptor[] _customShapes;
    private readonly MicroVoxelRegionDescriptor[] _microVoxelRegions;

    internal VoxelChunkSnapshot(
        ChunkCoordinate coordinate,
        long revision,
        VoxelCell[] cells,
        bool hasData,
        CustomShapeDescriptor[] customShapes,
        MicroVoxelRegionDescriptor[] microVoxelRegions)
    {
        if (cells.Length != WorldCoordinates.VoxelsPerChunk)
            throw new ArgumentException("A chunk snapshot must contain exactly 4096 voxel cells.", nameof(cells));

        Coordinate = coordinate;
        Revision = revision;
        _cells = cells;
        HasData = hasData;
        _customShapes = customShapes;
        _microVoxelRegions = microVoxelRegions;
        long estimatedBytes = (long)_cells.Length * 16;
        foreach (CustomShapeDescriptor descriptor in _customShapes)
            estimatedBytes = checked(estimatedBytes + descriptor.EstimatedBytes);
        foreach (MicroVoxelRegionDescriptor descriptor in _microVoxelRegions)
            estimatedBytes = checked(estimatedBytes + descriptor.EstimatedBytes);
        EstimatedBytes = estimatedBytes;
    }

    public ChunkCoordinate Coordinate { get; }
    public long Revision { get; }
    public long EstimatedBytes { get; }
    public bool HasData { get; }
    public ReadOnlyMemory<VoxelCell> Cells => _cells;
    public IReadOnlyList<CustomShapeDescriptor> CustomShapes => Array.AsReadOnly(_customShapes);
    public IReadOnlyList<MicroVoxelRegionDescriptor> MicroVoxelRegions => Array.AsReadOnly(_microVoxelRegions);

    public VoxelCell GetCell(int localX, int localY, int localZ)
    {
        ValidateLocal(localX, nameof(localX));
        ValidateLocal(localY, nameof(localY));
        ValidateLocal(localZ, nameof(localZ));
        int index = localX + WorldCoordinates.ChunkEdge *
            (localZ + WorldCoordinates.ChunkEdge * localY);
        return _cells[index];
    }

    public ushort GetVoxel(int localX, int localY, int localZ) =>
        GetCell(localX, localY, localZ).MaterialId;

    public ushort GetMicroVoxel(int localX, int localY, int localZ)
    {
        if ((uint)localX >= 256 || (uint)localY >= 256 || (uint)localZ >= 256)
            throw new ArgumentOutOfRangeException(nameof(localX));

        ushort materialId = 0;
        foreach (MicroVoxelRegionDescriptor descriptor in _microVoxelRegions)
        {
            if (descriptor.TryGetMaterial(localX, localY, localZ, out ushort candidate))
                materialId = candidate;
        }

        return materialId;
    }

    public VoxelCell[] CopyCells() => (VoxelCell[])_cells.Clone();

    public ushort[] CopyVoxels()
    {
        var materials = new ushort[_cells.Length];
        for (int i = 0; i < _cells.Length; i++)
            materials[i] = _cells[i].MaterialId;
        return materials;
    }

    private static void ValidateLocal(int value, string name)
    {
        if ((uint)value >= WorldCoordinates.ChunkEdge)
            throw new ArgumentOutOfRangeException(name);
    }
}
