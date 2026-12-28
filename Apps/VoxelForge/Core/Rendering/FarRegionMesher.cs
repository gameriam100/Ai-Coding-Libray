using System.Numerics;
using System.Runtime.CompilerServices;

namespace VoxelForge.Native;

/// <summary>
/// The tight bounds of a partial shape or microvoxel group inside one block cell.
/// X, Y, Z are chunk-local; min/max are microvoxels 0..16 (max exclusive).
/// Material is the dominant block's layer base + 1. Mask is the shape at 4x4x4
/// (see <see cref="FarShapeMask"/>); 0 draws the whole bounds. Micro marks microvoxels,
/// which are lit like cubes and not like the inside of a 3D block. Colors holds a material
/// per 4x4x4 cell (bit order of the mask; 0 means Material) when one is not enough; Solid
/// marks such a cell that is completely filled.
/// </summary>
internal readonly record struct FarBox(byte X, byte Y, byte Z,
    byte MinX, byte MinY, byte MinZ, byte MaxX, byte MaxY, byte MaxZ, ushort Material, ulong Mask = 0,
    bool Micro = false, ushort[]? Colors = null, bool Solid = false, ulong[]? Fine = null)
{
    // Colours count by content: each build makes new arrays for microvoxels.
    public bool Equals(FarBox other) =>
        (X, Y, Z, MinX, MinY, MinZ) == (other.X, other.Y, other.Z, other.MinX, other.MinY, other.MinZ) &&
        (MaxX, MaxY, MaxZ, Material, Mask, Micro, Solid) ==
            (other.MaxX, other.MaxY, other.MaxZ, other.Material, other.Mask, other.Micro, other.Solid) &&
        Fine.AsSpan().SequenceEqual(other.Fine) &&
        (ReferenceEquals(Colors, other.Colors) ||
            (Colors is not null && other.Colors is not null && Colors.AsSpan().SequenceEqual(other.Colors)));

    public override int GetHashCode() => HashCode.Combine(X, Y, Z, Material, Mask);
}

/// <summary>
/// A shape at 4x4x4: the sub-cells of 4^3 voxels that hold at least half their voxels,
/// bit x + 4 * (y + 4 * z). Thin shapes can come out empty.
/// </summary>
internal static class FarShapeMask
{
    private static readonly ConditionalWeakTable<ushort[], StrongBox<ulong>> Cache = new();

    /// <param name="layers">16^3 voxels, x + 16 * (z + 16 * y); 0 is empty. Scanned once.</param>
    public static ulong Of(ushort[] layers) => Cache.GetValue(layers, static voxels =>
    {
        Span<int> counts = stackalloc int[64];
        for (int i = 0; i < voxels.Length; i++)
            if (voxels[i] != 0) counts[((i & 15) >> 2) + 4 * ((i >> 10) + 4 * (((i >> 4) & 15) >> 2))]++;
        ulong mask = 0;
        for (int i = 0; i < 64; i++)
            if (counts[i] >= 32) mask |= 1UL << i;
        return new StrongBox<ulong>(mask);
    }).Value;

    private static readonly ConditionalWeakTable<ushort[], ulong[]> FineCache = new();

    /// <summary>The shape at 8x8x8, one word per y slice (bit x + 8 * z). Two of eight voxels fill
    /// a cell, so thin parts survive.</summary>
    public static ulong[] Fine(ushort[] layers) => FineCache.GetValue(layers, static voxels =>
    {
        Span<byte> counts = stackalloc byte[512];
        for (int i = 0; i < voxels.Length; i++)
            if (voxels[i] != 0) counts[((i & 15) >> 1) + 8 * (((i >> 4) & 15) >> 1) + 64 * (i >> 9)]++;
        var mask = new ulong[8];
        for (int i = 0; i < 512; i++)
            if (counts[i] >= 2) mask[i >> 6] |= 1UL << (i & 63);
        return mask;
    });

    private static readonly ConditionalWeakTable<ushort[], StrongBox<ushort[]?>> ColorCache = new();

    /// <summary>
    /// The most common material of each 4x4x4 sub-cell, in the mask's bit order (0: empty);
    /// null when all sub-cells agree, so one material describes the shape.
    /// </summary>
    public static ushort[]? Colors(ushort[] layers) => ColorCache.GetValue(layers, static voxels =>
    {
        var colors = new ushort[64];
        Span<ushort> cell = stackalloc ushort[64];
        ushort first = 0;
        bool several = false;
        for (int i = 0; i < 64; i++)
        {
            int cx = (i & 3) * 4, cy = ((i >> 2) & 3) * 4, cz = (i >> 4) * 4;
            for (int j = 0; j < 64; j++)
                cell[j] = voxels[cx + (j & 3) + 16 * (cz + (j >> 4) + 16 * (cy + ((j >> 2) & 3)))];
            cell.Sort();
            for (int j = 0, run = 0, best = 0; j < 64; j++)
            {
                if (cell[j] == 0) continue;
                run = j > 0 && cell[j] == cell[j - 1] ? run + 1 : 1;
                if (run > best) (best, colors[i]) = (run, cell[j]);
            }
            if (colors[i] == 0) continue;
            if (first == 0) first = colors[i];
            several |= colors[i] != first;
        }
        return new StrongBox<ushort[]?>(several ? colors : null);
    }).Value;
}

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

    /// <summary>True when both give the same far mesh.</summary>
    public bool Same(FarChunk other) => Boxes.AsSpan().SequenceEqual(other.Boxes) &&
        (Cells is null ? other.Cells is null : other.Cells is not null && Cells.AsSpan().SequenceEqual(other.Cells));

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
        public ulong Mask;
        public bool Unmasked;
        public bool Shaped;
        public ushort[]? Colors;
        public ulong[]? Fine;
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
        int maxX, int maxY, int maxZ, int count, ushort material, ulong mask = 0, bool micro = false,
        ushort[]? colors = null, ulong[]? fine = null)
    {
        if (material == 0 || maxX <= minX || maxY <= minY || maxZ <= minZ) return;
        int index = Index(x, y, z);
        if (_groups.TryGetValue(index, out Group? group)) group.Fine = null; // Mixed parts use 4x4x4.
        else _groups.Add(index, group = new Group { Fine = fine });
        group.MinX = Math.Min(group.MinX, minX);
        group.MinY = Math.Min(group.MinY, minY);
        group.MinZ = Math.Min(group.MinZ, minZ);
        group.MaxX = Math.Max(group.MaxX, maxX);
        group.MaxY = Math.Max(group.MaxY, maxY);
        group.MaxZ = Math.Max(group.MaxZ, maxZ);
        group.Colors ??= colors;
        group.Count += count;
        group.Mask |= mask;
        group.Unmasked |= mask == 0;
        group.Shaped |= !micro;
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
            bool full = group.Count >= 4096 && group.MinX == 0 && group.MinY == 0 && group.MinZ == 0 &&
                group.MaxX == 16 && group.MaxY == 16 && group.MaxZ == 16;
            // A full block of several materials stays a box, or it would lose its colours.
            if (full && group.Colors is null)
                SetCube(x, y, z, material);
            else
                boxes.Add(new FarBox((byte)x, (byte)y, (byte)z,
                    (byte)group.MinX, (byte)group.MinY, (byte)group.MinZ,
                    (byte)group.MaxX, (byte)group.MaxY, (byte)group.MaxZ, material,
                    group.Unmasked ? 0 : group.Mask, !group.Shaped, group.Colors, full, group.Fine));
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
/// One merged mesh for a 32^3 region (2x2x2 chunks). Level 1 keeps every block and shows
/// partial shapes at 4x4x4; levels 2 and 3 draw one cube for 2x2x2 and 4x4x4 blocks. A
/// coarse cell covers every block in it (a row one block thick as its bounds, anything wider
/// as the whole cube), so neighbouring levels cannot leave a gap. Pure and thread safe, so the renderer can run it
/// on a worker.
/// </summary>
internal static class FarRegionMesher
{
    public const int Size = 32;
    /// <summary>Most quads the 4x4x4 shapes of a region may take; above it they are plain bounds.</summary>
    public const int ShapeQuadBudget = 48_000;
    private const float Unit = 1f / 16f;

    /// <param name="chunkAt">Chunk by region-relative chunk coordinate: 0..1 are the
    /// region's own chunks, -1 and 2 are face neighbours used only for culling.
    /// Null means empty or unknown. Must be safe to call from this thread.</param>
    /// <param name="output">Quads in region-local block units with neutral lighting.</param>
    public static void Build(Func<int, int, int, FarChunk?> chunkAt, List<PackedVoxelVertex> output,
        CancellationToken token = default, int level = 1, int shapeQuadBudget = ShapeQuadBudget)
    {
        var chunks = new FarChunk?[64];
        for (int cz = -1; cz <= 2; cz++)
        for (int cy = -1; cy <= 2; cy++)
        for (int cx = -1; cx <= 2; cx++)
        {
            // Only the region's own chunks and those sharing a face matter.
            int outside = (cx is < 0 or > 1 ? 1 : 0) + (cy is < 0 or > 1 ? 1 : 0) + (cz is < 0 or > 1 ? 1 : 0);
            if (outside <= 1) chunks[cx + 1 + 4 * (cy + 1 + 4 * (cz + 1))] = chunkAt(cx, cy, cz);
        }

        var region = new Region(chunks);
        int cubeSize = RegionLod.CubeSize(level);
        int shapeDetail = 16 >> Math.Clamp(level, 1, 3);
        if (cubeSize == 1)
        {
            BuildBlocks(region, output, shapeQuadBudget, shapeDetail, token);
        }
        else
        {
            // Aggregate ordinary full blocks regardless of whether this region also contains
            // partial/custom shapes. Those shapes are meshed separately at the selected detail,
            // rather than forcing every ordinary block back through the full-resolution path.
            BuildCubes(region, cubeSize, output, token, includePartial: false);
            if (region.Boxes.Count > 0)
                BuildBlocks(region, output, shapeQuadBudget, shapeDetail, token, drawCubes: false);
        }
    }

    /// <summary>
    /// Builds one independently owned chunk mesh. The input contains exactly one chunk;
    /// neighboring chunk data is never consulted, so boundary faces remain owned by this
    /// chunk and cannot disappear when another chunk is rebuilt or evicted.
    /// Vertices are placed in the owning 32^3 region's coordinate space for the existing
    /// region transform, but the geometry is clipped to this chunk's 16^3 bounds.
    /// </summary>
    public static PackedVoxelVertex[] BuildChunkLod(FarChunk chunk, int chunkX, int chunkY, int chunkZ,
        int level, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (level is < 1 or > RegionLod.Levels)
            throw new ArgumentOutOfRangeException(nameof(level));

        var output = new List<PackedVoxelVertex>();
        // Build at the origin of the 32^3 region. Since a chunk is 16^3 and all
        // coarse cube widths (1, 2, 4) divide 16, no coarse cell can cross its boundary.
        // Supplying no adjacent chunks deliberately preserves all six boundary faces.
        Build((x, y, z) => x == 0 && y == 0 && z == 0 ? chunk : null,
            output, token, level: level);

        int offsetX = (chunkX & 1) * 16;
        int offsetY = (chunkY & 1) * 16;
        int offsetZ = (chunkZ & 1) * 16;
        if ((offsetX | offsetY | offsetZ) != 0)
        {
            for (int i = 0; i < output.Count; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                PackedVoxelVertex vertex = output[i];
                vertex.X = ShiftRegionPosition(vertex.X, offsetX);
                vertex.Y = ShiftRegionPosition(vertex.Y, offsetY);
                vertex.Z = ShiftRegionPosition(vertex.Z, offsetZ);
                output[i] = vertex;
            }
        }
        return output.ToArray();
    }

    /// <summary>Compatibility fallback for far-only chunks; the regular path now uses all three levels.</summary>
    public static PackedVoxelVertex[] BuildChunkFallback(FarChunk chunk, int chunkX, int chunkY, int chunkZ,
        CancellationToken token = default) => BuildChunkLod(chunk, chunkX, chunkY, chunkZ, level: 2, token);

    private static ushort ShiftRegionPosition(ushort packed, int offset)
    {
        float shifted = (PackedVoxelVertexBuilder.DecodePosition(packed) + offset) /
            PackedVoxelVertexBuilder.RegionSize;
        return (ushort)Math.Clamp((int)MathF.Round(shifted * ushort.MaxValue), 0, ushort.MaxValue);
    }

    private sealed class Region
    {
        private readonly FarChunk?[] _chunks;
        /// <summary>Partial cells by x + 32 * (y + 32 * z).</summary>
        public readonly Dictionary<int, FarBox> Boxes = new();

        public Region(FarChunk?[] chunks)
        {
            _chunks = chunks;
            for (int cz = 0; cz < 2; cz++)
            for (int cy = 0; cy < 2; cy++)
            for (int cx = 0; cx < 2; cx++)
                if (chunks[cx + 1 + 4 * (cy + 1 + 4 * (cz + 1))] is { } chunk)
                    foreach (FarBox box in chunk.Boxes)
                        Boxes[cx * 16 + box.X + Size * (cy * 16 + box.Y + Size * (cz * 16 + box.Z))] = box;
        }

        /// <summary>The box of a completely filled block of several materials.</summary>
        public bool SolidBox(int x, int y, int z, out FarBox box)
        {
            box = default;
            return (uint)x < Size && (uint)y < Size && (uint)z < Size &&
                Boxes.TryGetValue(x + Size * (y + Size * z), out box) && box.Solid;
        }

        /// <summary>Material of the full cube at a region-relative block, or 0.</summary>
        public ushort Cube(int x, int y, int z)
        {
            FarChunk? chunk = _chunks[((x + 16) >> 4) + 4 * (((y + 16) >> 4) + 4 * ((z + 16) >> 4))];
            return chunk?.Cells is { } cells ? cells[(x & 15) + 16 * ((y & 15) + 16 * (z & 15))] : (ushort)0;
        }
    }

    // Cell coordinates of (along the face axis, u, v), as GreedyMeshQuad orders them.
    private static (int X, int Y, int Z) Point(int face, int t, int u, int v) => face switch
    {
        0 or 1 => (u, t, v), 2 or 3 => (t, v, u), _ => (u, v, t)
    };

    private static void BuildBlocks(Region region, List<PackedVoxelVertex> output, int shapeQuadBudget,
        int detail, CancellationToken token, bool drawCubes = true)
    {
        const int p = Size + 2;
        var materials = new ushort[Size * Size * Size];
        var occupancy = new byte[p * p * p];
        bool hasCubes = false;

        var shapes = new List<PackedVoxelVertex>();
        bool coarse = false;
        // Over budget, the whole region steps down one detail before falling back to bounds.
        for (int n = detail; n >= 2 && !coarse; n /= 2)
        {
            shapes.Clear();
            coarse = true;
            foreach ((int index, FarBox box) in region.Boxes)
            {
                token.ThrowIfCancellationRequested();
                if (box.Mask == 0) continue;
                AddShape(shapes, region, index, box, n);
                if (shapes.Count / 4 > shapeQuadBudget) { coarse = false; break; }
            }
        }
        if (drawCubes)
        {
            for (int z = -1; z <= Size; z++)
            for (int y = -1; y <= Size; y++)
            for (int x = -1; x <= Size; x++)
            {
                bool inX = (uint)x < Size, inY = (uint)y < Size, inZ = (uint)z < Size;
                if ((inX ? 0 : 1) + (inY ? 0 : 1) + (inZ ? 0 : 1) > 1) continue;
                ushort material = region.Cube(x, y, z);
                if (region.SolidBox(x, y, z, out FarBox solid))
                {
                    // It hides its neighbours; over the shape budget it is merged like a cube.
                    occupancy[x + 1 + p * (y + 1 + p * (z + 1))] = 1;
                    if (coarse) continue;
                    material = solid.Material;
                }
                if (material == 0) continue;
                occupancy[x + 1 + p * (y + 1 + p * (z + 1))] = 1;
                if (!inX || !inY || !inZ) continue;
                materials[x + Size * (y + Size * z)] = material;
                hasCubes = true;
            }

            if (hasCubes)
            {
                var quads = new List<GreedyMeshQuad>();
                BinaryGreedyMesher.Mesh(Size, materials, occupancy, quads, token: token);
                CubeFaceVertices.Append(output, quads, 0, 0, 0);
            }
        }

        if (coarse) output.AddRange(shapes);

        foreach ((int index, FarBox box) in region.Boxes)
        {
            token.ThrowIfCancellationRequested();
            if (box.Mask != 0 && coarse || box.Solid && drawCubes && !coarse) continue;
            int x = index % Size, y = index / Size % Size, z = index / (Size * Size);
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
                    var (dx, dy, dz) = Point(face, positive ? 1 : -1, 0, 0);
                    if (region.Cube(x + dx, y + dy, z + dz) != 0 ||
                        region.SolidBox(x + dx, y + dy, z + dz, out _) ||
                        HiddenByBox(region, face, x + dx, y + dy, z + dz, u, v, uMax, vMax, coarse)) continue;
                }
                AddFace(output, face, x, y, z, plane, u, v, uMax, vMax, box.Material, Inside(box, plane), box.Micro);
            }
        }
    }

    // A face of a sub-block rectangle of one cell; plane, u and v are in voxels.
    private static void AddFace(List<PackedVoxelVertex> output, int face, int x, int y, int z,
        int plane, int u, int v, int uMax, int vMax, ushort material, bool inner = false, bool micro = false)
    {
        (int cellPlane, int cellU, int cellV) = face switch
        {
            0 or 1 => (y, x, z), 2 or 3 => (x, z, y), _ => (z, x, y)
        };
        // Microvoxel textures are mirrored on the bottom, west and north faces, as up close.
        bool flipU = micro && face is 3 or 5, flipV = micro && face == 1;
        CubeFaceVertices.Add(output, face, cellPlane + plane * Unit, cellU + u * Unit, cellV + v * Unit,
            (uMax - u) * Unit, (vMax - v) * Unit, CubeFaceVertices.FaceLayer(material - 1, face),
            flipU ? 1f - u * Unit : u * Unit, flipV ? 1f - v * Unit : v * Unit, 0f, 0f, 0f, inner,
            flipU ? -1f : 1f, flipV ? -1f : 1f);
    }

    // A face of a 3D block that is not on its cell's border.
    private static bool Inside(in FarBox box, int plane) => !box.Micro && plane is > 0 and < 16;

    private static bool Bit(ulong mask, (int X, int Y, int Z) p) => (mask >> (p.X + 4 * (p.Y + 4 * p.Z)) & 1) != 0;

    private static (int Min, int Max) Extent(in FarBox box, int axis) => axis switch
    {
        0 => (box.MinX, box.MaxX), 1 => (box.MinY, box.MaxY), _ => (box.MinZ, box.MaxZ)
    };

    /// <summary>A neighbouring cell drawn as plain bounds in this mesh covers the whole rectangle.</summary>
    private static bool HiddenByBox(Region region, int face, int x, int y, int z,
        int u, int v, int uMax, int vMax, bool coarse)
    {
        if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size ||
            !region.Boxes.TryGetValue(x + Size * (y + Size * z), out FarBox box) || coarse && box.Mask != 0)
            return false;
        (int min, int max) = Extent(box, face switch { 0 or 1 => 1, 2 or 3 => 0, _ => 2 });
        (int left, int right) = Extent(box, face is 2 or 3 ? 2 : 0);
        (int low, int high) = Extent(box, face is 0 or 1 ? 2 : 1);
        return (face % 2 == 0 ? min == 0 : max == 16) && left <= u && right >= uMax && low <= v && high >= vMax;
    }

    private static int Detail(in FarBox box, int n) => n == 8 && box.Fine is null ? 4 : n;

    private static bool Filled(in FarBox box, int n, (int X, int Y, int Z) p)
    {
        if (n == 8) return (box.Fine![p.Y] >> (p.X + 8 * p.Z) & 1) != 0;
        if (n == 4) return Bit(box.Mask, p);
        // 2x2x2: at least three of the eight 4x4x4 cells.
        return BitOperations.PopCount(box.Mask >> (2 * p.X + 8 * p.Y + 32 * p.Z) & 0x0033_0033UL) >= 3;
    }

    /// <summary>True when the neighbouring cell hides sub-face (u, v) completely.</summary>
    private static bool Covered(Region region, int face, int x, int y, int z, int u, int v, int n)
    {
        if (region.Cube(x, y, z) != 0 || region.SolidBox(x, y, z, out _)) return true;
        // Partial cells hide only inside this mesh: across the border another level may be drawn.
        if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size ||
            !region.Boxes.TryGetValue(x + Size * (y + Size * z), out FarBox box) || box.Mask == 0 ||
            Detail(box, n) != n) return false;
        bool positive = face % 2 == 0;
        (int min, int max) = Extent(box, face switch { 0 or 1 => 1, 2 or 3 => 0, _ => 2 });
        // The neighbour must reach the shared plane: its low side behind a positive face.
        if (positive ? min != 0 : max != 16) return false;
        (int uMin, int uMax) = Extent(box, face is 2 or 3 ? 2 : 0);
        (int vMin, int vMax) = Extent(box, face is 0 or 1 ? 2 : 1);
        int c = 16 / n;
        return u * c >= uMin && u * c + c <= uMax && v * c >= vMin && v * c + c <= vMax &&
            Filled(box, n, Point(face, positive ? 0 : n - 1, u, v));
    }

    /// <summary>The visible faces of an n x n x n proxy, merged, and clipped to its bounds.</summary>
    private static void AddShape(List<PackedVoxelVertex> output, Region region, int index, in FarBox box, int n)
    {
        n = Detail(box, n);
        int c = 16 / n;
        int x = index % Size, y = index / Size % Size, z = index / (Size * Size);
        for (int face = 0; face < 6; face++)
        {
            bool positive = face % 2 == 0;
            (int min, int max) = Extent(box, face switch { 0 or 1 => 1, 2 or 3 => 0, _ => 2 });
            (int uMin, int uMax) = Extent(box, face is 2 or 3 ? 2 : 0);
            (int vMin, int vMax) = Extent(box, face is 0 or 1 ? 2 : 1);
            for (int k = 0; k < n; k++)
            {
                ulong bits = 0;
                int next = positive ? k + 1 : k - 1;
                int plane = positive ? Math.Min(k * c + c, max) : Math.Max(k * c, min);
                for (int v = 0; v < n; v++)
                for (int u = 0; u < n; u++)
                {
                    if (!Filled(box, n, Point(face, k, u, v)) ||
                        (uint)next < n && Filled(box, n, Point(face, next, u, v))) continue;
                    if (plane == (positive ? 16 : 0))
                    {
                        var (dx, dy, dz) = Point(face, positive ? 1 : -1, 0, 0);
                        if (Covered(region, face, x + dx, y + dy, z + dz, u, v, n)) continue;
                    }
                    bits |= 1UL << (u + n * v);
                }
                while (bits != 0)
                {
                    int first = BitOperations.TrailingZeroCount(bits);
                    int u = first % n, v = first / n;
                    ushort material = MaterialAt(box, Point(face, k, u, v), n);
                    FarBox copy = box;
                    bool Same(int i, int j) => (bits >> (i + n * j) & 1) != 0 &&
                        MaterialAt(copy, Point(face, k, i, j), n) == material;
                    int width = 1, height = 1;
                    while (u + width < n && Same(u + width, v)) width++;
                    for (bool row = true; v + height < n; height++)
                    {
                        for (int i = u; i < u + width && row; i++) row = Same(i, v + height);
                        if (!row) break;
                    }
                    for (int j = v; j < v + height; j++)
                    for (int i = u; i < u + width; i++) bits &= ~(1UL << (i + n * j));
                    int u0 = Math.Max(u * c, uMin), u1 = Math.Min((u + width) * c, uMax);
                    int v0 = Math.Max(v * c, vMin), v1 = Math.Min((v + height) * c, vMax);
                    if (u1 > u0 && v1 > v0) AddFace(output, face, x, y, z, plane, u0, v0, u1, v1, material, Inside(box, plane), box.Micro);
                }
            }
        }
    }

    private static ushort MaterialAt(in FarBox box, (int X, int Y, int Z) p, int n)
    {
        ushort color = box.Colors is null ? (ushort)0
            : box.Colors[p.X * 4 / n + 4 * (p.Y * 4 / n + 4 * (p.Z * 4 / n))];
        return color != 0 ? color : box.Material;
    }

    /// <summary>One cube per s x s x s blocks.</summary>
    private static void BuildCubes(Region region, int s, List<PackedVoxelVertex> output, CancellationToken token,
        bool includePartial = true)
    {
        int n = Size / s, p = n + 2;
        var materials = new ushort[n * n * n];
        var occupancy = new byte[p * p * p];
        // Cells drawn as their bounds (voxels within the cell): thin rows of blocks, and cells
        // with no full cube but enough partial content.
        var partial = new List<(int X, int Y, int Z, int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ, ushort Material)>();
        Span<ushort> tops = stackalloc ushort[s * s];
        bool hasCubes = false;
        for (int cz = 0; cz < n; cz++)
        for (int cy = 0; cy < n; cy++)
        for (int cx = 0; cx < n; cx++)
        {
            token.ThrowIfCancellationRequested();
            // The colour seen from above: the topmost block of each column, the commonest wins.
            int columns = 0, volume = 0;
            int minX = s * 16, minY = s * 16, minZ = s * 16, maxX = 0, maxY = 0, maxZ = 0;
            ushort top = 0;
            void Grow(int x0, int y0, int z0, int x1, int y1, int z1, ushort material)
            {
                minX = Math.Min(minX, x0);
                minY = Math.Min(minY, y0);
                minZ = Math.Min(minZ, z0);
                maxX = Math.Max(maxX, x1);
                if (y1 > maxY) (maxY, top) = (y1, material);
                maxZ = Math.Max(maxZ, z1);
            }
            for (int z = 0; z < s; z++)
            for (int x = 0; x < s; x++)
            {
                bool topmost = true;
                for (int y = s - 1; y >= 0; y--)
                {
                    ushort material = includePartial &&
                        region.SolidBox(cx * s + x, cy * s + y, cz * s + z, out FarBox solid)
                            ? solid.Material : region.Cube(cx * s + x, cy * s + y, cz * s + z);
                    if (material == 0) continue;
                    if (topmost) tops[columns++] = material;
                    topmost = false;
                    Grow(x * 16, y * 16, z * 16, x * 16 + 16, y * 16 + 16, z * 16 + 16, material);
                }
            }
            if (columns > 0)
            {
                ushort best = 0;
                int bestCount = 0;
                for (int i = 0; i < columns; i++)
                {
                    int count = 0;
                    for (int j = 0; j < columns; j++)
                        if (tops[j] == tops[i]) count++;
                    if (count > bestCount) (best, bestCount) = (tops[i], count);
                }
                top = best;
                // Pillars and walls one block thick keep their outline; anything wider is a cube.
                if (maxX - minX > 16 && maxZ - minZ > 16)
                {
                    materials[cx + n * (cy + n * cz)] = best;
                    occupancy[cx + 1 + p * (cy + 1 + p * (cz + 1))] = 1;
                    hasCubes = true;
                    continue;
                }
            }

            if (includePartial)
            {
                for (int z = 0; z < s; z++)
                for (int y = 0; y < s; y++)
                for (int x = 0; x < s; x++)
                {
                    if (!region.Boxes.TryGetValue(cx * s + x + Size * (cy * s + y + Size * (cz * s + z)), out FarBox box))
                        continue;
                    volume += box.Mask != 0 ? BitOperations.PopCount(box.Mask) * 64
                        : (box.MaxX - box.MinX) * (box.MaxY - box.MinY) * (box.MaxZ - box.MinZ);
                    Grow(x * 16 + box.MinX, y * 16 + box.MinY, z * 16 + box.MinZ,
                        x * 16 + box.MaxX, y * 16 + box.MaxY, z * 16 + box.MaxZ, box.Material);
                }
            }
            // Full blocks in thin cells keep their silhouette; partial/custom boxes are
            // included here only for the legacy all-in-one coarse path.
            if (columns > 0 || (includePartial && volume >= s * s * s * 128))
                partial.Add((cx, cy, cz, minX, minY, minZ, maxX, maxY, maxZ, top));
        }

        // Faces on the region border are hidden only by full blocks behind their whole area,
        // whatever level the neighbour is drawn at.
        for (int face = 0; face < 6; face++)
        for (int v = 0; v < n; v++)
        for (int u = 0; u < n; u++)
        {
            bool positive = face % 2 == 0;
            bool covered = true;
            for (int j = 0; j < s && covered; j++)
            for (int i = 0; i < s && covered; i++)
            {
                var (x, y, z) = Point(face, positive ? Size : -1, u * s + i, v * s + j);
                covered = region.Cube(x, y, z) != 0 || region.SolidBox(x, y, z, out _);
            }
            if (!covered) continue;
            var (hx, hy, hz) = Point(face, positive ? n : -1, u, v);
            occupancy[hx + 1 + p * (hy + 1 + p * (hz + 1))] = 1;
        }

        if (hasCubes)
        {
            var quads = new List<GreedyMeshQuad>();
            BinaryGreedyMesher.Mesh(n, materials, occupancy, quads,
                maxQuadSize: BinaryGreedyMesher.MaxUvQuadSize / s, token: token);
            foreach (GreedyMeshQuad q in quads)
                CubeFaceVertices.Add(output, q.Face, q.Plane * s, q.U * s, q.V * s, q.Width * s, q.Height * s,
                    CubeFaceVertices.FaceLayer(q.Material - 1, q.Face), 0f, 0f, 0f, 0f, 0f);
        }

        foreach (var cell in partial)
        for (int face = 0; face < 6; face++)
        {
            bool positive = face % 2 == 0;
            (int plane, int u, int v, int uMax, int vMax) = face switch
            {
                0 or 1 => (positive ? cell.MaxY : cell.MinY, cell.MinX, cell.MinZ, cell.MaxX, cell.MaxZ),
                2 or 3 => (positive ? cell.MaxX : cell.MinX, cell.MinZ, cell.MinY, cell.MaxZ, cell.MaxY),
                _ => (positive ? cell.MaxZ : cell.MinZ, cell.MinX, cell.MinY, cell.MaxX, cell.MaxY)
            };
            if (plane == (positive ? s * 16 : 0))
            {
                var (dx, dy, dz) = Point(face, positive ? 1 : -1, 0, 0);
                if (occupancy[cell.X + dx + 1 + p * (cell.Y + dy + 1 + p * (cell.Z + dz + 1))] != 0) continue;
            }
            AddFace(output, face, cell.X * s, cell.Y * s, cell.Z * s, plane, u, v, uMax, vMax, cell.Material);
        }
    }
}
