namespace VoxelForge.Engine.World;

public enum VoxelCellKind : byte
{
    Empty = 0,
    Solid = 1,
    CustomShape = 2
}

public readonly record struct VoxelCell(ushort MaterialId, VoxelCellKind Kind, ulong ShapeDescriptorId)
{
    public static VoxelCell Empty => default;

    public static VoxelCell Solid(ushort materialId)
    {
        if (materialId == 0)
            throw new ArgumentOutOfRangeException(nameof(materialId));
        return new VoxelCell(materialId, VoxelCellKind.Solid, 0);
    }

    public static VoxelCell Custom(ushort fallbackMaterialId, ulong descriptorId)
    {
        if (fallbackMaterialId == 0)
            throw new ArgumentOutOfRangeException(nameof(fallbackMaterialId));
        if (descriptorId == 0)
            throw new ArgumentOutOfRangeException(nameof(descriptorId));
        return new VoxelCell(fallbackMaterialId, VoxelCellKind.CustomShape, descriptorId);
    }

    public bool IsOccupied => Kind != VoxelCellKind.Empty;

    public void Validate()
    {
        switch (Kind)
        {
            case VoxelCellKind.Empty when MaterialId == 0 && ShapeDescriptorId == 0:
            case VoxelCellKind.Solid when MaterialId != 0 && ShapeDescriptorId == 0:
            case VoxelCellKind.CustomShape when MaterialId != 0 && ShapeDescriptorId != 0:
                return;
            default:
                throw new ArgumentException("Voxel cell kind, material, and descriptor ID are inconsistent.");
        }
    }
}

public sealed class CustomShapeDescriptor
{
    public const int Edge = 16;
    public const int CellCount = Edge * Edge * Edge;
    public const int OccupancyByteCount = CellCount / 8;

    private readonly byte[] _occupancy;
    private readonly byte[]? _materialIndices;
    private readonly ushort[] _materialPalette;

    public CustomShapeDescriptor(
        ulong id,
        ReadOnlySpan<byte> occupancy,
        ReadOnlySpan<byte> materialIndices = default,
        ReadOnlySpan<ushort> materialPalette = default)
    {
        if (id == 0)
            throw new ArgumentOutOfRangeException(nameof(id));
        if (occupancy.Length != OccupancyByteCount)
            throw new ArgumentException("Custom shape occupancy must contain exactly 512 bytes.", nameof(occupancy));

        if (!materialIndices.IsEmpty && materialIndices.Length != CellCount)
            throw new ArgumentException("Custom shape material indices must contain exactly 4096 entries.", nameof(materialIndices));
        if (!materialIndices.IsEmpty && materialPalette.IsEmpty)
            throw new ArgumentException("A material palette is required when per-cell material indices are supplied.", nameof(materialPalette));
        if (materialPalette.Length > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(materialPalette));

        _occupancy = occupancy.ToArray();
        _materialIndices = materialIndices.IsEmpty ? null : materialIndices.ToArray();
        _materialPalette = materialPalette.ToArray();

        if (_materialPalette.Any(material => material == 0))
            throw new ArgumentException("Material ID zero is reserved for empty space.", nameof(materialPalette));

        if (_materialIndices is not null)
        {
            for (int i = 0; i < _materialIndices.Length; i++)
                if (IsOccupiedIndex(i) && _materialIndices[i] >= _materialPalette.Length)
                    throw new ArgumentException("An occupied shape cell references a missing palette entry.", nameof(materialIndices));
        }

        Id = id;
        OccupiedCellCount = CountOccupied();
    }

    public ulong Id { get; }
    public int OccupiedCellCount { get; }
    public bool HasPerCellMaterials => _materialIndices is not null;
    public ReadOnlyMemory<byte> Occupancy => _occupancy;
    public ReadOnlyMemory<byte> MaterialIndices => _materialIndices ?? Array.Empty<byte>();
    public ReadOnlyMemory<ushort> MaterialPalette => _materialPalette;
    public long EstimatedBytes => _occupancy.LongLength +
        (_materialIndices?.LongLength ?? 0) + (long)_materialPalette.Length * sizeof(ushort);

    public bool IsOccupied(int x, int y, int z) =>
        IsOccupiedIndex(GetIndex(x, y, z));

    public ushort GetMaterial(int x, int y, int z, ushort fallbackMaterialId)
    {
        int index = GetIndex(x, y, z);
        if (!IsOccupiedIndex(index))
            return 0;
        if (_materialIndices is null)
            return fallbackMaterialId;
        return _materialPalette[_materialIndices[index]];
    }

    public byte[] CopyOccupancy() => (byte[])_occupancy.Clone();
    public byte[]? CopyMaterialIndices() => _materialIndices is null ? null : (byte[])_materialIndices.Clone();
    public ushort[] CopyMaterialPalette() => (ushort[])_materialPalette.Clone();

    private bool IsOccupiedIndex(int index) =>
        (_occupancy[index >> 3] & (1 << (index & 7))) != 0;

    private int CountOccupied()
    {
        int count = 0;
        foreach (byte value in _occupancy)
            count += System.Numerics.BitOperations.PopCount((uint)value);
        return count;
    }

    private static int GetIndex(int x, int y, int z)
    {
        if ((uint)x >= Edge || (uint)y >= Edge || (uint)z >= Edge)
            throw new ArgumentOutOfRangeException(nameof(x), "Custom shape coordinates must be in the 16³ local range.");
        return x + Edge * (z + Edge * y);
    }
}

public enum MicroVoxelEncoding : byte
{
    Uniform = 0,
    RepeatedPattern = 1
}

public readonly record struct MicroVoxelBounds(
    int MinX, int MinY, int MinZ,
    int MaxX, int MaxY, int MaxZ)
{
    public bool IsValid =>
        MinX >= 0 && MinY >= 0 && MinZ >= 0 &&
        MaxX < 256 && MaxY < 256 && MaxZ < 256 &&
        MinX <= MaxX && MinY <= MaxY && MinZ <= MaxZ;

    public bool Contains(int x, int y, int z) =>
        x >= MinX && x <= MaxX &&
        y >= MinY && y <= MaxY &&
        z >= MinZ && z <= MaxZ;
}

public sealed class MicroVoxelRegionDescriptor
{
    private readonly ulong[] _occupancy;
    private readonly ushort[] _materials;

    public MicroVoxelRegionDescriptor(
        ulong id,
        ChunkCoordinate ownerChunk,
        MicroVoxelBounds bounds,
        MicroVoxelEncoding encoding,
        ushort uniformMaterialId = 0,
        int patternSizeX = 1,
        int patternSizeY = 1,
        int patternSizeZ = 1,
        ReadOnlySpan<ulong> occupancy = default,
        ReadOnlySpan<ushort> materials = default,
        int patternOriginX = 0,
        int patternOriginY = 0,
        int patternOriginZ = 0)
    {
        if (id == 0)
            throw new ArgumentOutOfRangeException(nameof(id));
        if (!bounds.IsValid)
            throw new ArgumentException("Microvoxel bounds must be ordered and remain inside one 256³ chunk.", nameof(bounds));

        if (encoding == MicroVoxelEncoding.Uniform)
        {
            if (uniformMaterialId == 0)
                throw new ArgumentOutOfRangeException(nameof(uniformMaterialId));
            _occupancy = Array.Empty<ulong>();
            _materials = Array.Empty<ushort>();
        }
        else if (encoding == MicroVoxelEncoding.RepeatedPattern)
        {
            if ((uint)(patternSizeX - 1) >= 16 ||
                (uint)(patternSizeY - 1) >= 16 ||
                (uint)(patternSizeZ - 1) >= 16)
                throw new ArgumentOutOfRangeException(nameof(patternSizeX), "Repeated microvoxel pattern dimensions must be between 1 and 16.");

            int patternCount = checked(patternSizeX * patternSizeY * patternSizeZ);
            int requiredWords = (patternCount + 63) / 64;
            if (occupancy.Length != requiredWords || materials.Length != patternCount)
                throw new ArgumentException("Repeated pattern occupancy/material arrays do not match the pattern dimensions.");

            _occupancy = occupancy.ToArray();
            _materials = materials.ToArray();
            for (int i = 0; i < _materials.Length; i++)
            {
                bool occupied = (_occupancy[i >> 6] & (1UL << (i & 63))) != 0;
                if (occupied && _materials[i] == 0)
                    throw new ArgumentException("Occupied repeated-pattern cells require a nonzero material ID.", nameof(materials));
                if (!occupied && _materials[i] != 0)
                    throw new ArgumentException("Empty repeated-pattern cells must have material ID zero.", nameof(materials));
            }

            PatternSizeX = patternSizeX;
            PatternSizeY = patternSizeY;
            PatternSizeZ = patternSizeZ;
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(encoding));
        }

        Id = id;
        OwnerChunk = ownerChunk;
        Bounds = bounds;
        Encoding = encoding;
        UniformMaterialId = uniformMaterialId;
        PatternOriginX = patternOriginX;
        PatternOriginY = patternOriginY;
        PatternOriginZ = patternOriginZ;
    }

    public ulong Id { get; }
    public ChunkCoordinate OwnerChunk { get; }
    public MicroVoxelBounds Bounds { get; }
    public MicroVoxelEncoding Encoding { get; }
    public ushort UniformMaterialId { get; }
    public int PatternSizeX { get; }
    public int PatternSizeY { get; }
    public int PatternSizeZ { get; }
    public int PatternOriginX { get; }
    public int PatternOriginY { get; }
    public int PatternOriginZ { get; }
    public long EstimatedBytes => (long)_occupancy.Length * sizeof(ulong) +
        (long)_materials.Length * sizeof(ushort);

    public bool TryGetMaterial(int localX, int localY, int localZ, out ushort materialId)
    {
        if (!Bounds.Contains(localX, localY, localZ))
        {
            materialId = 0;
            return false;
        }

        if (Encoding == MicroVoxelEncoding.Uniform)
        {
            materialId = UniformMaterialId;
            return true;
        }

        int x = WorldCoordinates.FloorMod(localX - PatternOriginX, PatternSizeX);
        int y = WorldCoordinates.FloorMod(localY - PatternOriginY, PatternSizeY);
        int z = WorldCoordinates.FloorMod(localZ - PatternOriginZ, PatternSizeZ);
        int index = x + PatternSizeX * (z + PatternSizeZ * y);
        bool occupied = (_occupancy[index >> 6] & (1UL << (index & 63))) != 0;
        materialId = occupied ? _materials[index] : (ushort)0;
        return occupied;
    }

    public ulong[] CopyOccupancy() => (ulong[])_occupancy.Clone();
    public ushort[] CopyMaterials() => (ushort[])_materials.Clone();
}
