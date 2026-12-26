using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>The faces of the see-through copy of what is about to be placed.</summary>
internal static class PreviewGhost
{
    /// <summary>Up to this many texture pixels the ghost shows its texture: 64 block faces.</summary>
    public const int TexturedPixels = 64 * 256;
    public const int MaximumFaces = 24 * 1024;
    private const float Outset = 0.002f;

    /// <summary>
    /// The visible faces of the block in every cell, shaded as the placed block is by day.
    /// <paramref name="pixel"/> gives the unshaded colour of one texture pixel (face, material, column, row from below), <paramref name="average"/>
    /// the colour of a whole face for ghosts too big to be textured. Faces between two full
    /// cubes of the group are left out.
    /// </summary>
    public static List<PreviewQuad> Faces(IReadOnlySet<Cell> cells, BakedBlockShape shape,
        Func<int, int, int, int, PreviewColor> pixel, Func<int, int, PreviewColor> average, float size = 1f, bool flat = false)
    {
        var faces = new List<PreviewQuad>();
        var exposed = new List<(Cell Cell, BakedQuad Quad)>();
        int pixels = 0;
        foreach (Cell cell in cells)
        foreach (BakedQuad quad in shape.Quads)
        {
            if (shape.IsFullCube && cells.Contains(Neighbour(cell, quad.Face))) continue;
            exposed.Add((cell, quad));
            pixels += quad.Width * quad.Height;
            if (exposed.Count > MaximumFaces) return faces;
        }

        bool textured = !flat && pixels <= TexturedPixels;
        foreach ((Cell cell, BakedQuad quad) in exposed)
        {
            if (!textured)
            {
                faces.Add(Face(cell, quad, quad.U, quad.V, quad.Width, quad.Height, average(quad.Face, quad.Material), size));
                continue;
            }
            for (int v = quad.V; v < quad.V + quad.Height; v++)
            for (int u = quad.U; u < quad.U + quad.Width; u++)
                faces.Add(Face(cell, quad, u, v, 1, 1, pixel(quad.Face, quad.Material, u, v), size));
        }
        return faces;
    }

    // Day light with the sun high and a little to the east, so the two sides differ.
    private static float Shade(BakedQuad quad)
    {
        float up = quad.Face == 0 ? 1f : quad.Face == 1 ? -1f : 0f;
        float sun = quad.Face == 0 ? 0.94f : quad.Face == 2 ? 0.35f : 0f;
        return quad.OnEdge
            ? FaceShading.Outer(0.72f + 0.28f * sun, FaceShading.Orientation(up), 1f, 0f)
            : FaceShading.Inner(sun);
    }

    private static Cell Neighbour(Cell cell, int face) => face switch
    {
        0 => cell with { Y = cell.Y + 1 },
        1 => cell with { Y = cell.Y - 1 },
        2 => cell with { X = cell.X + 1 },
        3 => cell with { X = cell.X - 1 },
        4 => cell with { Z = cell.Z + 1 },
        _ => cell with { Z = cell.Z - 1 }
    };

    /// <summary>Faces 0 to 5 are +y, -y, +x, -x, +z, -z; (u, v) as in the chunk meshes, in 1/16.</summary>
    private static PreviewQuad Face(Cell cell, BakedQuad quad, int u, int v, int width, int height, PreviewColor color, float size)
    {
        float shade = Shade(quad);
        color = color with { R = color.R * shade, G = color.G * shade, B = color.B * shade };
        int face = quad.Face;
        sbyte sign = (sbyte)(face % 2 == 0 ? 1 : -1);
        byte axis = (byte)(face <= 1 ? 1 : face <= 3 ? 0 : 2);
        float plane = quad.Plane / 16f + sign * Outset;
        float u0 = u / 16f, u1 = (u + width) / 16f, v0 = v / 16f, v1 = (v + height) / 16f;
        (float x0, float y0, float z0) = Point(u0, v0);
        (float x1, float y1, float z1) = Point(u1, v0);
        (float x2, float y2, float z2) = Point(u1, v1);
        (float x3, float y3, float z3) = Point(u0, v1);
        return new PreviewQuad(x0, y0, z0, x1, y1, z1, x2, y2, z2, x3, y3, z3, axis, sign, color);

        (float, float, float) Point(float cu, float cv)
        {
            (float x, float y, float z) = face switch { 0 or 1 => (cu, plane, cv), 2 or 3 => (plane, cv, cu), _ => (cu, cv, plane) };
            return ((cell.X + x) * size, (cell.Y + y) * size, (cell.Z + z) * size);
        }
    }
}
