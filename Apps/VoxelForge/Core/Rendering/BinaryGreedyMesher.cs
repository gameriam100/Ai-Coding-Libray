/*
Binary greedy meshing, ported and adapted from cgerikj/binary-greedy-meshing
(column bit masks for hidden-face culling, trailing-zero-count run merging).

MIT License

Copyright (c) 2020 Erik Johansson

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/

using System.Buffers;
using System.Numerics;

namespace VoxelForge.Native;

/// <summary>
/// A merged cube face. Faces: 0 +Y, 1 -Y, 2 +X, 3 -X, 4 +Z, 5 -Z.
/// Plane is the cell boundary along the face axis. (U, V) is (x, z) for Y faces,
/// (z, y) for X faces and (x, y) for Z faces.
/// </summary>
internal readonly record struct GreedyMeshQuad(
    byte Face, byte Plane, byte U, byte V, byte Width, byte Height, ushort Material);

internal static class BinaryGreedyMesher
{
    /// <summary>Longest quad side whose UVs still fit the packed vertex UV range.</summary>
    public const int MaxUvQuadSize = 16;

    /// <param name="size">Cells per edge, 1 to 62 (chunks use 16, far regions 32).</param>
    /// <param name="materials">size^3 cells, x + size * (y + size * z). Zero is not drawn.</param>
    /// <param name="occupancy">(size + 2)^3 halo, (x + 1) + p * ((y + 1) + p * (z + 1)).
    /// Nonzero cells hide the faces that touch them, whether or not they are drawn.</param>
    public static void Mesh(int size, ReadOnlySpan<ushort> materials, ReadOnlySpan<byte> occupancy,
        List<GreedyMeshQuad> output, bool cullHiddenFaces = true, int maxQuadSize = MaxUvQuadSize,
        CancellationToken token = default)
    {
        if (size is < 1 or > 62) throw new ArgumentOutOfRangeException(nameof(size));
        if (maxQuadSize < 1) throw new ArgumentOutOfRangeException(nameof(maxQuadSize));
        int p = size + 2;
        if (materials.Length != size * size * size)
            throw new ArgumentException("Materials must hold size^3 cells.", nameof(materials));
        if (occupancy.Length != p * p * p)
            throw new ArgumentException("Occupancy must hold (size + 2)^3 cells.", nameof(occupancy));

        // One bit column per (u, v) for each axis (0 = Y, 1 = X, 2 = Z faces).
        // Bit t + 1 is cell t along the axis; bits 0 and size + 1 are the halo.
        int area = size * size;
        ulong[] drawn = ArrayPool<ulong>.Shared.Rent(3 * area);
        ulong[] solid = ArrayPool<ulong>.Shared.Rent(3 * area);
        ulong[] rows = ArrayPool<ulong>.Shared.Rent(area);
        try
        {
        Array.Clear(drawn, 0, 3 * area);
        Array.Clear(solid, 0, 3 * area);
        Array.Clear(rows, 0, area);
        for (int z = 0, i = 0; z < size; z++)
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++, i++)
        {
            if (materials[i] == 0) continue;
            drawn[x + size * z] |= 2UL << y;
            drawn[area + z + size * y] |= 2UL << x;
            drawn[2 * area + x + size * y] |= 2UL << z;
        }
        if (cullHiddenFaces)
        {
            for (int z = 0, i = 0; z < p; z++)
            for (int y = 0; y < p; y++)
            for (int x = 0; x < p; x++, i++)
            {
                if (occupancy[i] == 0) continue;
                bool innerX = (uint)(x - 1) < (uint)size;
                bool innerY = (uint)(y - 1) < (uint)size;
                bool innerZ = (uint)(z - 1) < (uint)size;
                if (innerX && innerZ) solid[x - 1 + size * (z - 1)] |= 1UL << y;
                if (innerZ && innerY) solid[area + z - 1 + size * (y - 1)] |= 1UL << x;
                if (innerX && innerY) solid[2 * area + x - 1 + size * (y - 1)] |= 1UL << z;
            }
        }

        ulong inner = (1UL << size) - 1;
        // rows[t * size + v], bit u. Reused between all six face directions.
        for (int face = 0; face < 6; face++)
        {
            token.ThrowIfCancellationRequested();
            int axis = face >> 1;
            bool positive = (face & 1) == 0;
            ulong usedPlanes = 0;
            for (int v = 0; v < size; v++)
            for (int u = 0; u < size; u++)
            {
                int column = axis * area + u + size * v;
                ulong bits = drawn[column];
                if (bits == 0) continue;
                bits &= ~(positive ? solid[column] >> 1 : solid[column] << 1);
                bits = (bits >> 1) & inner;
                usedPlanes |= bits;
                for (; bits != 0; bits &= bits - 1)
                    rows[BitOperations.TrailingZeroCount(bits) * size + v] |= 1UL << u;
            }

            // Material array steps along the face normal, U and V.
            (int stepT, int stepU, int stepV) = axis switch
            {
                0 => (size, 1, area),
                1 => (1, area, size),
                _ => (area, 1, size)
            };
            for (; usedPlanes != 0; usedPlanes &= usedPlanes - 1)
            {
                int t = BitOperations.TrailingZeroCount(usedPlanes);
                Span<ulong> plane = rows.AsSpan(t * size, size);
                for (int v = 0; v < size; v++)
                {
                    while (plane[v] != 0)
                    {
                        int u = BitOperations.TrailingZeroCount(plane[v]);
                        int start = t * stepT + u * stepU + v * stepV;
                        ushort material = materials[start];
                        int run = Math.Min(maxQuadSize, BitOperations.TrailingZeroCount(~(plane[v] >> u)));
                        int width = 1;
                        while (width < run && materials[start + width * stepU] == material) width++;
                        ulong mask = ((1UL << width) - 1) << u;
                        int height = 1;
                        for (; height < maxQuadSize && v + height < size && (plane[v + height] & mask) == mask; height++)
                        {
                            int row = start + height * stepV;
                            int x = 0;
                            while (x < width && materials[row + x * stepU] == material) x++;
                            if (x < width) break;
                        }
                        for (int y = v; y < v + height; y++) plane[y] &= ~mask;
                        output.Add(new GreedyMeshQuad((byte)face, (byte)(positive ? t + 1 : t),
                            (byte)u, (byte)v, (byte)width, (byte)height, material));
                    }
                }
            }
        }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(drawn);
            ArrayPool<ulong>.Shared.Return(solid);
            ArrayPool<ulong>.Shared.Return(rows);
        }
    }
}
