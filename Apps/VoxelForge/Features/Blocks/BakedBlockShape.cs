using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace VoxelForge.Native;

internal readonly record struct BakedQuad(byte Face, byte Plane, byte U, byte V, byte Width, byte Height, bool OnEdge);

internal sealed class BakedBlockShape
{
    private const int Size = 16;
    private static readonly ConditionalWeakTable<bool[], BakedBlockShape> Cache = new();
    public static BakedBlockShape Cube { get; } = Bake(Enumerable.Repeat(true, Size * Size * Size).ToArray());
    public BakedQuad[] Quads { get; }
    public bool IsFullCube { get; }
    public int DetailQuadCount { get; }
    public PackedVoxelVertex[]? Detail { get; set; }
    private readonly ushort[][] _edges;

    private BakedBlockShape(BakedQuad[] quads, ushort[][] edges, bool fullCube)
    {
        Quads = quads;
        _edges = edges;
        IsFullCube = fullCube;
        DetailQuadCount = quads.Count(quad => !quad.OnEdge);
    }

    public static BakedBlockShape For(bool[] shape) => Cache.GetValue(shape, Bake);
    public int EdgeRow(int face, int row) => _edges[face][row];

    private static BakedBlockShape Bake(bool[] shape)
    {
        bool Filled(int x, int y, int z) =>
            (uint)x < Size && (uint)y < Size && (uint)z < Size && shape[x + Size * (z + Size * y)];

        var quads = new List<BakedQuad>();
        var edges = new ushort[6][];
        var rows = new ushort[Size];
        for (int face = 0; face < 6; face++)
        {
            edges[face] = new ushort[Size];
            bool positive = face is 0 or 2 or 4;
            int edgeSlice = positive ? Size - 1 : 0;
            for (int slice = 0; slice < Size; slice++)
            {
                Array.Clear(rows);
                for (int v = 0; v < Size; v++)
                for (int u = 0; u < Size; u++)
                {
                    (int x, int y, int z) = face switch
                    {
                        0 or 1 => (u, slice, v),
                        2 or 3 => (slice, v, u),
                        _ => (u, v, slice)
                    };
                    if (!Filled(x, y, z)) continue;
                    if (slice == edgeSlice) edges[face][v] |= (ushort)(1 << u);
                    int step = positive ? 1 : -1;
                    bool hidden = face switch
                    {
                        0 or 1 => Filled(x, y + step, z),
                        2 or 3 => Filled(x + step, y, z),
                        _ => Filled(x, y, z + step)
                    };
                    if (!hidden) rows[v] |= (ushort)(1 << u);
                }
                for (int v = 0; v < Size; v++)
                for (int u = 0; u < Size; u++)
                {
                    if ((rows[v] & (1 << u)) == 0) continue;
                    int width = 1;
                    while (u + width < Size && (rows[v] & (1 << (u + width))) != 0) width++;
                    int mask = ((1 << width) - 1) << u;
                    int height = 1;
                    while (v + height < Size && (rows[v + height] & mask) == mask) height++;
                    for (int row = v; row < v + height; row++) rows[row] = (ushort)(rows[row] & ~mask);
                    quads.Add(new BakedQuad((byte)face, (byte)(positive ? slice + 1 : slice),
                        (byte)u, (byte)v, (byte)width, (byte)height, slice == edgeSlice));
                }
            }
        }
        return new BakedBlockShape(quads.ToArray(), edges, shape.All(filled => filled));
    }
}
