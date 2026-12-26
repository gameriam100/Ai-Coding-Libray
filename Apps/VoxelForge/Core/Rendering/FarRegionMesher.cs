namespace VoxelForge.Native;

/// <summary>
/// The tight bounds of a partial shape or microvoxel group inside one block cell.
/// X, Y, Z are chunk-local; min/max are microvoxels 0..16 (max exclusive).
/// Material is the dominant block's layer base + 1.
/// </summary>
internal readonly record struct FarBox(byte X, byte Y, byte Z,
    byte MinX, byte MinY, byte MinZ, byte MaxX, byte MaxY, byte MaxZ, ushort Material);

/// <summary>Immutable far-representation input of one 16^3 chunk.</summary>
internal sealed class FarChunk
{
    public const int Size = 16;

    /// <summary>Full cubes as layer base + 1, x + 16 * (y + 16 * z); null when none.</summary>
    public ushort[]? Cells { get; }
    public FarBox[] Boxes { get; }

    public FarChunk(ushort[]? cells, FarBox[] boxes)
    {
        if (cells is not null && cells.Length != Size * Size * Size)
            throw new ArgumentException("Far cells must cover a 16^3 chunk.", nameof(cells));
        Cells = cells;
        Boxes = boxes;
    }

    public bool IsEmpty => Cells is null && Boxes.Length == 0;

    public bool IsCube(int x, int y, int z) =>
        Cells is not null && Cells[x + Size * (y + Size * z)] != 0;

    /// <summary>True when the point lies inside a full cube of a loaded chunk.</summary>
    public static bool IsInsideCube(IReadOnlyDictionary<(int X, int Y, int Z), FarChunk> chunks,
        float x, float y, float z)
    {
        int bx = (int)MathF.Floor(x), by = (int)MathF.Floor(y), bz = (int)MathF.Floor(z);
        return chunks.TryGetValue((bx >> 4, by >> 4, bz >> 4), out FarChunk? chunk) &&
            chunk.IsCube(bx & 15, by & 15, bz & 15);
    }
}

/// <summary>
/// Collects a chunk's plain cubes and sub-block voxels. A cell whose voxels fill
/// all 16^3 becomes a cube; anything else becomes its bounding box.
/// </summary>
internal sealed class FarChunkBuilder
{
    private sealed class Group
    {
        public int MinX = 16, MinY = 16, MinZ = 16, MaxX, MaxY, MaxZ, Count;
        public readonly Dictionary<ushort, int> Materials = new();
    }

    private ushort[]? _cells;
    private readonly Dictionary<int, Group> _groups = new();

    public void SetCube(int x, int y, int z, ushort material)
    {
        if (material == 0) return;
        (_cells ??= new ushort[4096])[Index(x, y, z)] = material;
    }

    /// <summary>Adds voxels [min, max) of one material to a block cell.</summary>
    public void AddVoxels(int x, int y, int z, int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ, ushort material) =>
        AddBox(x, y, z, minX, minY, minZ, maxX, maxY, maxZ,
            (maxX - minX) * (maxY - minY) * (maxZ - minZ), material);

    /// <summary>
    /// Adds a part of a block cell known by its bounds, voxel count and dominant
    /// material, so a shape placed many times is only scanned once.
    /// </summary>
    public void AddBox(int x, int y, int z, int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ, int count, ushort material)
    {
        if (material == 0 || maxX <= minX || maxY <= minY || maxZ <= minZ) return;
        int index = Index(x, y, z);
        if (!_groups.TryGetValue(index, out Group? group)) _groups.Add(index, group = new Group());
        group.MinX = Math.Min(group.MinX, minX);
        group.MinY = Math.Min(group.MinY, minY);
        group.MinZ = Math.Min(group.MinZ, minZ);
        group.MaxX = Math.Max(group.MaxX, maxX);
        group.MaxY = Math.Max(group.MaxY, maxY);
        group.MaxZ = Math.Max(group.MaxZ, maxZ);
        group.Count += count;
        group.Materials[material] = group.Materials.GetValueOrDefault(material) + count;
    }

    /// <summary>Adds a custom shape.</summary>
    /// <param name="occupancy">16^3 voxels, x + 16 * (z + 16 * y).</param>
    /// <param name="voxelMaterials">Optional index into <paramref name="materials"/> per voxel.</param>
    /// <param name="materials">Layer base + 1 per shape material, or the block's own at 0.</param>
    public void AddShape(int x, int y, int z, ReadOnlySpan<bool> occupancy,
        ReadOnlySpan<byte> voxelMaterials, ReadOnlySpan<ushort> materials)
    {
        if (occupancy.Length != 4096) throw new ArgumentException("Shapes are 16^3.", nameof(occupancy));
        for (int i = 0; i < 4096; i++)
        {
            if (!occupancy[i]) continue;
            int m = voxelMaterials.Length == 4096 && voxelMaterials[i] < materials.Length ? voxelMaterials[i] : 0;
            int vx = i & 15, vz = (i >> 4) & 15, vy = i >> 8;
            AddVoxels(x, y, z, vx, vy, vz, vx + 1, vy + 1, vz + 1, materials[m]);
        }
    }

    /// <summary>Returns the chunk; the builder must not be reused.</summary>
    public FarChunk Build()
    {
        var boxes = new List<FarBox>(_groups.Count);
        foreach ((int index, Group group) in _groups)
        {
            if (_cells is not null && _cells[index] != 0) continue;
            ushort material = 0;
            int best = 0;
            foreach ((ushort candidate, int count) in group.Materials)
                if (count > best || (count == best && candidate < material)) (material, best) = (candidate, count);
            int x = index & 15, y = (index >> 4) & 15, z = index >> 8;
            if (group.Count >= 4096 && group.MinX == 0 && group.MinY == 0 && group.MinZ == 0 &&
                group.MaxX == 16 && group.MaxY == 16 && group.MaxZ == 16)
                SetCube(x, y, z, material);
            else
                boxes.Add(new FarBox((byte)x, (byte)y, (byte)z,
                    (byte)group.MinX, (byte)group.MinY, (byte)group.MinZ,
                    (byte)group.MaxX, (byte)group.MaxY, (byte)group.MaxZ, material));
        }
        return new FarChunk(_cells, boxes.ToArray());
    }

    private static int Index(int x, int y, int z)
    {
        if ((uint)x >= 16 || (uint)y >= 16 || (uint)z >= 16) throw new ArgumentOutOfRangeException(nameof(x));
        return x + 16 * (y + 16 * z);
    }
}

/// <summary>
/// One merged mesh for a 32^3 region (2x2x2 chunks) at block resolution. Pure and
/// thread safe, so the renderer can run it on a worker.
/// </summary>
internal static class FarRegionMesher
{
    public const int Size = 32;

    /// <param name="chunkAt">Chunk by region-relative chunk coordinate: 0..1 are the
    /// region's own chunks, -1 and 2 are face neighbours used only for culling.
    /// Null means empty or unknown. Must be safe to call from this thread.</param>
    /// <param name="output">Quads in region-local block units with neutral lighting.</param>
    public static void Build(Func<int, int, int, FarChunk?> chunkAt, List<PackedVoxelVertex> output,
        CancellationToken token = default)
    {
        const int p = Size + 2;
        var materials = new ushort[Size * Size * Size];
        var occupancy = new byte[p * p * p];
        var chunks = new FarChunk?[64];
        for (int cz = -1; cz <= 2; cz++)
        for (int cy = -1; cy <= 2; cy++)
        for (int cx = -1; cx <= 2; cx++)
        {
            // Only the region's own chunks and those sharing a face matter.
            int outside = (cx is < 0 or > 1 ? 1 : 0) + (cy is < 0 or > 1 ? 1 : 0) + (cz is < 0 or > 1 ? 1 : 0);
            if (outside <= 1) chunks[cx + 1 + 4 * (cy + 1 + 4 * (cz + 1))] = chunkAt(cx, cy, cz);
        }

        bool Solid(int x, int y, int z)
        {
            FarChunk? chunk = chunks[((x + 16) >> 4) + 4 * (((y + 16) >> 4) + 4 * ((z + 16) >> 4))];
            return chunk is not null && chunk.IsCube(x & 15, y & 15, z & 15);
        }

        bool hasCubes = false;
        for (int z = -1; z <= Size; z++)
        for (int y = -1; y <= Size; y++)
        for (int x = -1; x <= Size; x++)
        {
            bool inX = (uint)x < Size, inY = (uint)y < Size, inZ = (uint)z < Size;
            if ((inX ? 0 : 1) + (inY ? 0 : 1) + (inZ ? 0 : 1) > 1 || !Solid(x, y, z)) continue;
            occupancy[x + 1 + p * (y + 1 + p * (z + 1))] = 1;
            if (!inX || !inY || !inZ) continue;
            FarChunk chunk = chunks[((x + 16) >> 4) + 4 * (((y + 16) >> 4) + 4 * ((z + 16) >> 4))]!;
            materials[x + Size * (y + Size * z)] = chunk.Cells![(x & 15) + 16 * ((y & 15) + 16 * (z & 15))];
            hasCubes = true;
        }

        if (hasCubes)
        {
            var quads = new List<GreedyMeshQuad>();
            BinaryGreedyMesher.Mesh(Size, materials, occupancy, quads, token: token);
            CubeFaceVertices.Append(output, quads, 0, 0, 0);
        }

        const float unit = 1f / 16f;
        for (int cz = 0; cz < 2; cz++)
        for (int cy = 0; cy < 2; cy++)
        for (int cx = 0; cx < 2; cx++)
        {
            token.ThrowIfCancellationRequested();
            FarChunk? chunk = chunks[cx + 1 + 4 * (cy + 1 + 4 * (cz + 1))];
            if (chunk is null) continue;
            foreach (FarBox box in chunk.Boxes)
            {
                int x = cx * 16 + box.X, y = cy * 16 + box.Y, z = cz * 16 + box.Z;
                for (int face = 0; face < 6; face++)
                {
                    bool positive = face % 2 == 0;
                    (int plane, int u, int v, int uMax, int vMax) = face switch
                    {
                        0 or 1 => (positive ? box.MaxY : box.MinY, box.MinX, box.MinZ, box.MaxX, box.MaxZ),
                        2 or 3 => (positive ? box.MaxX : box.MinX, box.MinZ, box.MinY, box.MaxZ, box.MaxY),
                        _ => (positive ? box.MaxZ : box.MinZ, box.MinX, box.MinY, box.MaxX, box.MaxY)
                    };
                    if (plane == (positive ? 16 : 0))
                    {
                        int step = positive ? 1 : -1;
                        if (Solid(x + (face is 2 or 3 ? step : 0), y + (face is 0 or 1 ? step : 0),
                            z + (face is 4 or 5 ? step : 0))) continue;
                    }
                    (int cellPlane, int cellU, int cellV) = face switch
                    {
                        0 or 1 => (y, x, z), 2 or 3 => (x, z, y), _ => (z, x, y)
                    };
                    CubeFaceVertices.Add(output, face, cellPlane + plane * unit, cellU + u * unit, cellV + v * unit,
                        (uMax - u) * unit, (vMax - v) * unit, CubeFaceVertices.FaceLayer(box.Material - 1, face),
                        u * unit, v * unit, 0f, 0f, 0f);
                }
            }
        }
    }
}
