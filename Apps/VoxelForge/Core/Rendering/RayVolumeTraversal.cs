using System;
using System.Numerics;

namespace VoxelForge.Native;

/// <summary>
/// Result of <see cref="RayVolumeTraversal.Trace"/>. Position fields are chunk microvoxels
/// (0..255). Axis/Sign give the hit face normal (Axis -1: the ray started inside a voxel).
/// </summary>
internal readonly record struct RayVolumeHit(
    float T, int X, int Y, int Z, int Axis, int Sign, int LayerBase, int Steps);

/// <summary>
/// CPU reference of the two-level DDA that the ray shader ports. It walks integer
/// microvoxel coordinates and skips the largest empty aligned block at each step:
/// 64 (chunk mask), 16 (empty cell, or a ray that misses the shape's bounds), 4 (shape
/// mask), 2 (from the same 128-bit word group) or 1. Entering a shape cell with small
/// bounds the ray jumps to them; a completely filled box is a hit at once. Each step crosses
/// one face and never moves backwards, so it terminates without epsilon nudging.
/// </summary>
internal static class RayVolumeTraversal
{
    /// <summary>Upper bound on loop iterations: one axis crossing per microvoxel line.</summary>
    public const int MaxSteps = 3 * 256;

    /// <param name="origin">Ray origin in chunk microvoxels (chunk spans 0..256).</param>
    /// <param name="direction">Non-zero; T is measured in its length units.</param>
    public static bool Trace(RayChunkVolume volume, Vector3 origin, Vector3 direction, out RayVolumeHit hit) =>
        Trace(volume, new RayChunkVolume.Bounds(volume.MinX, volume.MinY, volume.MinZ,
            volume.MaxX, volume.MaxY, volume.MaxZ), origin, direction, out hit);

    /// <summary>One proxy box of the draw: what a fragment of that box traces.</summary>
    public static bool Trace(RayChunkVolume volume, in RayChunkVolume.Bounds box, Vector3 origin,
        Vector3 direction, out RayVolumeHit hit)
    {
        hit = default;
        Span<float> o = stackalloc float[3] { origin.X, origin.Y, origin.Z };
        Span<float> d = stackalloc float[3] { direction.X, direction.Y, direction.Z };
        Span<float> inverse = stackalloc float[3];
        Span<int> min = stackalloc int[3] { box.MinX, box.MinY, box.MinZ };
        Span<int> max = stackalloc int[3] { box.MaxX, box.MaxY, box.MaxZ };
        Span<int> p = stackalloc int[3];

        // Clip to the proxy box of the draw.
        float entry = 0f, exit = float.MaxValue;
        int axis = -1;
        for (int a = 0; a < 3; a++)
        {
            if (MathF.Abs(d[a]) < 1e-8f) d[a] = d[a] < 0 ? -1e-8f : 1e-8f;
            inverse[a] = 1f / d[a];
            float near = ((d[a] > 0 ? min[a] : max[a]) - o[a]) * inverse[a];
            float far = ((d[a] > 0 ? max[a] : min[a]) - o[a]) * inverse[a];
            if (near > entry) { entry = near; axis = a; }
            exit = MathF.Min(exit, far);
        }
        if (entry >= exit) return false;

        for (int a = 0; a < 3; a++)
            p[a] = Math.Clamp((int)MathF.Floor(o[a] + d[a] * entry), min[a], max[a] - 1);
        if (axis >= 0) p[axis] = d[axis] > 0 ? min[axis] : max[axis] - 1;

        float t = entry;
        int lastCell = -1;
        Span<int> boxLow = stackalloc int[3];
        Span<int> boxHigh = stackalloc int[3];
        // A ray starting inside opaque cubes (camera in rock) passes through them until
        // it has left; meshes cull those faces too.
        bool open = axis >= 0;
        ReadOnlySpan<uint> cells = volume.Cells;
        for (int step = 0; step < MaxSteps; step++)
        {
            int size;
            int x = p[0], y = p[1], z = p[2];
            if ((volume.CoarseMask >> ((x >> 6) + 4 * ((y >> 6) + 4 * (z >> 6))) & 1UL) == 0)
            {
                open = true;
                size = 64;
            }
            else
            {
                int index = (x >> 4) + 16 * ((y >> 4) + 16 * (z >> 4));
                uint cell = cells[index];
                bool entered = index != lastCell;
                lastCell = index;
                if ((cell & 0xFFFF) == RayChunkVolume.StopMarker)
                {
                    if (open) return false;
                    size = 16;
                }
                else if (cell == 0)
                {
                    open = true;
                    size = 16;
                }
                else
                {
                    open = true;
                    RayShapeData shape = volume.Shapes[(int)(cell & 0xFFFF) - 1];
                    bool solid = entered && shape.IsSolidBox, missed = false;
                    // A shape without the test keeps its bounds to itself: solid means full.
                    if (entered && shape.WorthBoundsTest)
                    {
                        // Slab test against the shape's bounds, clipped to the proxy box.
                        float boxEntry = float.MinValue, boxExit = float.MaxValue;
                        int boxAxis = 0;
                        for (int a = 0; a < 3; a++)
                        {
                            int cellOrigin = p[a] & ~15;
                            boxLow[a] = Math.Max(cellOrigin + (a == 0 ? shape.MinX : a == 1 ? shape.MinY : shape.MinZ), min[a]);
                            boxHigh[a] = Math.Min(cellOrigin + (a == 0 ? shape.MaxX : a == 1 ? shape.MaxY : shape.MaxZ), max[a]);
                            float near = ((d[a] > 0 ? boxLow[a] : boxHigh[a]) - o[a]) * inverse[a];
                            float far = ((d[a] > 0 ? boxHigh[a] : boxLow[a]) - o[a]) * inverse[a];
                            if (near > boxEntry) { boxEntry = near; boxAxis = a; }
                            boxExit = MathF.Min(boxExit, far);
                        }
                        missed = MathF.Max(boxEntry, t) >= boxExit;
                        solid &= !missed;
                        if (!missed && boxEntry > t)
                        {
                            // Start where the ray enters the bounds, never stepping backwards.
                            axis = boxAxis;
                            t = boxEntry;
                            for (int a = 0; a < 3; a++)
                            {
                                int at = Math.Clamp((int)MathF.Floor(o[a] + d[a] * t), boxLow[a], boxHigh[a] - 1);
                                if (a == axis) at = d[a] > 0 ? boxLow[a] : boxHigh[a] - 1;
                                p[a] = solid ? at : d[a] > 0 ? Math.Max(at, p[a]) : Math.Min(at, p[a]);
                            }
                        }
                        else if (solid)
                            for (int a = 0; a < 3; a++) p[a] = Math.Clamp(p[a], boxLow[a], boxHigh[a] - 1);
                        (x, y, z) = (p[0], p[1], p[2]);
                    }

                    int lx = x & 15, ly = y & 15, lz = z & 15;
                    if (missed)
                        size = 16;
                    else if (!solid && (shape.CoarseMask >> ((lx >> 2) + 4 * ((ly >> 2) + 4 * (lz >> 2))) & 1UL) == 0)
                        size = 4;
                    else if (solid || shape.IsOccupied(lx, ly, lz))
                    {
                        int layerBase = shape.HasMaterials
                            ? shape.Materials[lx + 16 * (ly + 16 * lz)] - 1
                            : (int)(cell >> 16 & 0x7FFF);
                        int sign = axis < 0 ? 0 : d[axis] > 0 ? -1 : 1;
                        hit = new RayVolumeHit(t, x, y, z, axis, sign, layerBase, step);
                        return true;
                    }
                    else
                    {
                        // The 2^3 block lies in two channels of the word group just read.
                        int word = RayShapeData.WordIndex(lx & ~1, ly, lz);
                        uint pair = shape.Bits[word] | shape.Bits[word + 1];
                        size = (pair >> ((ly & 2) + 4 * (lz & 6)) & 0x33u) == 0 ? 2 : 1;
                    }
                }
            }

            // Leave the aligned empty block through its nearest face.
            float next = float.MaxValue;
            for (int a = 0; a < 3; a++)
            {
                int boundary = (p[a] & ~(size - 1)) + (d[a] > 0 ? size : 0);
                float crossing = (boundary - o[a]) * inverse[a];
                if (crossing < next) { next = crossing; axis = a; }
            }
            for (int a = 0; a < 3; a++)
            {
                int low = p[a] & ~(size - 1), high = low + size - 1;
                if (a == axis)
                    p[a] = d[a] > 0 ? high + 1 : low - 1;
                else
                {
                    // Stay inside the block on the other axes and never step backwards.
                    int at = (int)MathF.Floor(o[a] + d[a] * next);
                    p[a] = d[a] > 0 ? Math.Clamp(at, p[a], high) : Math.Clamp(at, low, p[a]);
                }
            }
            t = MathF.Max(t, next);
            if (p[axis] < min[axis] || p[axis] >= max[axis]) return false;
        }
        return false;
    }
}
