using System;
using System.Numerics;

namespace VoxelForge.Native;

/// <summary>
/// Small Demo 7 voxel world. Occupancy uses the same one-bit-per-voxel,
/// 4x4x8 packed layout as voxray.c, with 8-cubed and 64-cubed occupancy summaries.
/// This class owns the authoritative cells and is safe to edit from the UI thread
/// while the OpenGL thread snapshots revisions for texture uploads.
/// </summary>
internal sealed class Demo7VoxelWorld
{
    public const int Width = 128;
    public const int Height = 64;
    public const int Depth = 128;
    public const int BrickSize = 8;
    public const int LargeSize = 64;

    private const int PackedWidth = Width / 4;
    private const int PackedHeight = Height / 4;
    private const int PackedDepth = Depth / 8;
    private const int BrickWidth = Width / BrickSize;
    private const int BrickHeight = Height / BrickSize;
    private const int BrickDepth = Depth / BrickSize;
    private const int LargeWidth = Width / LargeSize;
    private const int LargeHeight = Height / LargeSize;
    private const int LargeDepth = Depth / LargeSize;

    private readonly object _sync = new();
    private readonly uint[] _packedOccupancy = new uint[PackedWidth * PackedHeight * PackedDepth * 4];
    private readonly byte[] _brickOccupancy = new byte[BrickWidth * BrickHeight * BrickDepth];
    private readonly byte[] _largeOccupancy = new byte[LargeWidth * LargeHeight * LargeDepth];
    private readonly byte[] _materials = new byte[Width * Height * Depth];
    private readonly ushort[] _brickCounts = new ushort[BrickWidth * BrickHeight * BrickDepth];
    private readonly int[] _largeCounts = new int[LargeWidth * LargeHeight * LargeDepth];
    private int _revision;
    private int _solidCount;

    public int Revision { get { lock (_sync) return _revision; } }
    public int SolidCount { get { lock (_sync) return _solidCount; } }

    public Demo7VoxelWorld()
    {
        BuildDemoTerrain();
        _revision = 1;
    }

    public bool TryGetGpuSnapshot(int knownRevision, out Demo7VoxelGpuSnapshot? snapshot)
    {
        lock (_sync)
        {
            if (_revision == knownRevision)
            {
                snapshot = null;
                return false;
            }

            snapshot = new Demo7VoxelGpuSnapshot(
                _revision,
                (uint[])_packedOccupancy.Clone(),
                (byte[])_brickOccupancy.Clone(),
                (byte[])_largeOccupancy.Clone(),
                (byte[])_materials.Clone());
            return true;
        }
    }

    public byte GetMaterial(int x, int y, int z)
    {
        if (!InBounds(x, y, z)) return 0;
        lock (_sync) return _materials[CellIndex(x, y, z)];
    }

    public bool TryRaycast(Demo7VoxelRay ray, float maximumDistance, out Demo7VoxelHit hit)
    {
        lock (_sync) return TryRaycastNoLock(ray, maximumDistance, out hit);
    }

    public bool TryApplyEdit(Demo7VoxelRay ray, bool place, byte material,
        float maximumDistance, out Demo7VoxelEditResult result)
    {
        lock (_sync)
        {
            if (!TryRaycastNoLock(ray, maximumDistance, out Demo7VoxelHit hit))
            {
                result = default;
                return false;
            }

            int x = hit.X;
            int y = hit.Y;
            int z = hit.Z;
            if (place)
            {
                if (material == 0)
                {
                    result = default;
                    return false;
                }

                Vector3 normal = hit.Normal;
                if (normal.LengthSquared() < 0.5f)
                {
                    Vector3 direction = Vector3.Normalize(ray.Direction);
                    if (MathF.Abs(direction.X) >= MathF.Abs(direction.Y) &&
                        MathF.Abs(direction.X) >= MathF.Abs(direction.Z))
                        normal = new Vector3(direction.X > 0 ? -1 : 1, 0, 0);
                    else if (MathF.Abs(direction.Y) >= MathF.Abs(direction.Z))
                        normal = new Vector3(0, direction.Y > 0 ? -1 : 1, 0);
                    else
                        normal = new Vector3(0, 0, direction.Z > 0 ? -1 : 1);
                }

                x += (int)normal.X;
                y += (int)normal.Y;
                z += (int)normal.Z;
                if (!InBounds(x, y, z) || _materials[CellIndex(x, y, z)] != 0)
                {
                    result = default;
                    return false;
                }

                SetVoxelNoLock(x, y, z, material);
            }
            else
            {
                SetVoxelNoLock(x, y, z, 0);
            }

            _revision++;
            result = new Demo7VoxelEditResult(x, y, z, material, place);
            return true;
        }
    }

    private void BuildDemoTerrain()
    {
        for (int z = 0; z < Depth; z++)
        for (int x = 0; x < Width; x++)
        {
            float height = 11f +
                5f * MathF.Sin(x * 0.075f) * MathF.Cos(z * 0.082f) +
                2.2f * MathF.Sin((x + z) * 0.038f);
            int top = Math.Clamp((int)height, 4, Height - 8);
            for (int y = 0; y <= top; y++)
            {
                byte material = y == top ? Demo7VoxelMaterials.Grass :
                    y >= top - 3 ? Demo7VoxelMaterials.Dirt : Demo7VoxelMaterials.Stone;
                SetVoxelNoLock(x, y, z, material);
            }
        }

        // A small, obvious starter structure provides vertical faces to target
        // immediately, without requiring the player to dig into the terrain.
        for (int y = 1; y <= 8; y++)
        for (int z = 58; z <= 62; z++)
        for (int x = 58; x <= 62; x++)
        {
            bool shell = x == 58 || x == 62 || z == 58 || z == 62 || y == 1 || y == 8;
            if (shell) SetVoxelNoLock(x, y, z, Demo7VoxelMaterials.Wood);
        }
    }

    private bool TryRaycastNoLock(Demo7VoxelRay ray, float maximumDistance, out Demo7VoxelHit hit)
    {
        hit = default;
        if (!float.IsFinite(maximumDistance) || maximumDistance <= 0 ||
            ray.Direction.LengthSquared() < 1e-10f)
            return false;

        Vector3 direction = Vector3.Normalize(ray.Direction);
        float near = 0f;
        float far = maximumDistance;
        Vector3 entryNormal = Vector3.Zero;
        if (!IntersectAxis(ray.Origin.X, direction.X, 0f, Width, 0, ref near, ref far, ref entryNormal) ||
            !IntersectAxis(ray.Origin.Y, direction.Y, 0f, Height, 1, ref near, ref far, ref entryNormal) ||
            !IntersectAxis(ray.Origin.Z, direction.Z, 0f, Depth, 2, ref near, ref far, ref entryNormal) ||
            far < 0f || near > far)
            return false;

        float t = MathF.Max(0f, near) + 0.0001f;
        Vector3 normal = entryNormal;
        int maximumSteps = Width + Height + Depth + 8;
        for (int step = 0; step < maximumSteps && t <= far; step++)
        {
            Vector3 point = ray.Origin + direction * t;
            int x = (int)MathF.Floor(point.X);
            int y = (int)MathF.Floor(point.Y);
            int z = (int)MathF.Floor(point.Z);
            if (!InBounds(x, y, z)) break;

            int largeIndex = (x / LargeSize) + LargeWidth *
                ((y / LargeSize) + LargeHeight * (z / LargeSize));
            int brickIndex = (x / BrickSize) + BrickWidth *
                ((y / BrickSize) + BrickHeight * (z / BrickSize));
            int groupSize = _largeOccupancy[largeIndex] == 0 ? LargeSize :
                _brickOccupancy[brickIndex] == 0 ? BrickSize : 1;

            if (groupSize == 1 && _materials[CellIndex(x, y, z)] != 0)
            {
                if (normal.LengthSquared() < 0.5f)
                {
                    if (MathF.Abs(direction.X) >= MathF.Abs(direction.Y) &&
                        MathF.Abs(direction.X) >= MathF.Abs(direction.Z))
                        normal = new Vector3(direction.X > 0 ? -1 : 1, 0, 0);
                    else if (MathF.Abs(direction.Y) >= MathF.Abs(direction.Z))
                        normal = new Vector3(0, direction.Y > 0 ? -1 : 1, 0);
                    else
                        normal = new Vector3(0, 0, direction.Z > 0 ? -1 : 1);
                }
                hit = new Demo7VoxelHit(x, y, z, _materials[CellIndex(x, y, z)], normal, t);
                return true;
            }

            int gx = (x / groupSize) * groupSize;
            int gy = (y / groupSize) * groupSize;
            int gz = (z / groupSize) * groupSize;
            float tx = NextBoundaryTime(ray.Origin.X, direction.X, gx, groupSize);
            float ty = NextBoundaryTime(ray.Origin.Y, direction.Y, gy, groupSize);
            float tz = NextBoundaryTime(ray.Origin.Z, direction.Z, gz, groupSize);
            float next = MathF.Min(tx, MathF.Min(ty, tz));
            if (!float.IsFinite(next) || next > far) break;

            float epsilon = MathF.Max(0.0001f, MathF.Abs(next) * 0.000001f);
            normal = Vector3.Zero;
            if (tx <= next + epsilon) normal.X = direction.X > 0 ? -1 : 1;
            if (ty <= next + epsilon && normal == Vector3.Zero) normal.Y = direction.Y > 0 ? -1 : 1;
            if (tz <= next + epsilon && normal == Vector3.Zero) normal.Z = direction.Z > 0 ? -1 : 1;
            t = MathF.Max(next + epsilon, t + epsilon);
        }

        return false;
    }

    private static float NextBoundaryTime(float origin, float direction, int groupOrigin, int size)
    {
        if (MathF.Abs(direction) < 1e-8f) return float.PositiveInfinity;
        float boundary = direction > 0 ? groupOrigin + size : groupOrigin;
        return (boundary - origin) / direction;
    }

    private static bool IntersectAxis(float origin, float direction, float minimum, float maximum,
        int axis, ref float near, ref float far, ref Vector3 entryNormal)
    {
        if (MathF.Abs(direction) < 1e-8f)
            return origin >= minimum && origin <= maximum;

        float a = (minimum - origin) / direction;
        float b = (maximum - origin) / direction;
        float axisNear = MathF.Min(a, b);
        float axisFar = MathF.Max(a, b);
        if (axisNear > near)
        {
            near = axisNear;
            float sign = direction > 0 ? -1f : 1f;
            entryNormal = axis switch
            {
                0 => new Vector3(sign, 0, 0),
                1 => new Vector3(0, sign, 0),
                _ => new Vector3(0, 0, sign)
            };
        }
        far = MathF.Min(far, axisFar);
        return near <= far;
    }

    private void SetVoxelNoLock(int x, int y, int z, byte material)
    {
        int cell = CellIndex(x, y, z);
        byte previous = _materials[cell];
        if (previous == material) return;

        int packedTexel = (x / 4) + PackedWidth *
            ((y / 4) + PackedHeight * (z / 8));
        int packedIndex = packedTexel * 4 + (x & 3);
        uint bit = 1u << ((y & 3) + ((z & 7) << 2));
        bool wasOccupied = previous != 0;
        bool isOccupied = material != 0;

        if (wasOccupied != isOccupied)
        {
            if (isOccupied)
            {
                _packedOccupancy[packedIndex] |= bit;
                _solidCount++;
            }
            else
            {
                _packedOccupancy[packedIndex] &= ~bit;
                _solidCount--;
            }

            int bx = x / BrickSize, by = y / BrickSize, bz = z / BrickSize;
            int brick = bx + BrickWidth * (by + BrickHeight * bz);
            int gx = x / LargeSize, gy = y / LargeSize, gz = z / LargeSize;
            int large = gx + LargeWidth * (gy + LargeHeight * gz);
            if (isOccupied)
            {
                if (_brickCounts[brick]++ == 0) _brickOccupancy[brick] = 1;
                if (_largeCounts[large]++ == 0) _largeOccupancy[large] = 1;
            }
            else
            {
                if (--_brickCounts[brick] == 0) _brickOccupancy[brick] = 0;
                if (--_largeCounts[large] == 0) _largeOccupancy[large] = 0;
            }
        }

        _materials[cell] = material;
    }

    private static int CellIndex(int x, int y, int z) => x + Width * (y + Height * z);
    private static bool InBounds(int x, int y, int z) =>
        (uint)x < Width && (uint)y < Height && (uint)z < Depth;
}

internal readonly record struct Demo7VoxelRay(Vector3 Origin, Vector3 Direction);
internal readonly record struct Demo7VoxelHit(int X, int Y, int Z, byte Material, Vector3 Normal, float Distance);
internal readonly record struct Demo7VoxelEditResult(int X, int Y, int Z, byte Material, bool Placed);

internal sealed record Demo7VoxelGpuSnapshot(
    int Revision,
    uint[] PackedOccupancy,
    byte[] BrickOccupancy,
    byte[] LargeOccupancy,
    byte[] Materials);

internal static class Demo7VoxelMaterials
{
    public const byte Empty = 0;
    public const byte Grass = 1;
    public const byte Dirt = 2;
    public const byte Stone = 3;
    public const byte Sand = 4;
    public const byte Wood = 5;
    public const byte Leaves = 6;
    public const byte Brick = 7;
    public const byte Glass = 8;

    public static byte FromBlockId(string blockId)
    {
        string id = blockId.ToLowerInvariant();
        if (id.Contains("leaves") || id.Contains("leaf")) return Leaves;
        if (id.Contains("grass")) return Grass;
        if (id.Contains("dirt") || id.Contains("mud")) return Dirt;
        if (id.Contains("stone") || id.Contains("rock")) return Stone;
        if (id.Contains("sand")) return Sand;
        if (id.Contains("wood") || id.Contains("log") || id.Contains("plank")) return Wood;
        if (id.Contains("brick")) return Brick;
        if (id.Contains("glass")) return Glass;
        return Brick;
    }

    public static string ToBlockId(byte material) => material switch
    {
        Grass => "grass_block",
        Dirt => "dirt",
        Stone => "stone",
        Sand => "sand",
        Wood => "oak_log",
        Leaves => "oak_leaves",
        Brick => "bricks",
        Glass => "glass",
        _ => "grass_block"
    };
}

/// <summary>Runtime selection for the first Demo 7 engine vertical slice.</summary>
internal static class Demo7EngineMode
{
    public static bool Active { get; set; } = true;
}
