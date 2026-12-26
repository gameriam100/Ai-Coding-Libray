using System;

namespace VoxelForge.Native;

/// <summary>
/// Keeps preview geometry away from the eye: a bar right in front of the camera would
/// cover the screen. Vertices are x, y, z, r, g, b, a; every three make a triangle.
/// </summary>
internal static class PreviewNearFilter
{
    private const int Stride = 7;
    private const int Triangle = Stride * 3;

    /// <summary>The triangles that stay further than <paramref name="radius"/>; the input itself when all do.</summary>
    public static float[] Apply(float[] vertices, double eyeX, double eyeY, double eyeZ, double radius)
    {
        float[]? kept = null;
        int count = 0;
        for (int start = 0; start + Triangle <= vertices.Length; start += Triangle)
        {
            if (IsNear(vertices, start, eyeX, eyeY, eyeZ, radius))
            {
                if (kept is null)
                {
                    kept = new float[vertices.Length];
                    Array.Copy(vertices, kept, start);
                    count = start;
                }
                continue;
            }
            if (kept is null) continue;
            Array.Copy(vertices, start, kept, count, Triangle);
            count += Triangle;
        }
        return kept is null ? vertices : kept.AsSpan(0, count).ToArray();
    }

    private static bool IsNear(float[] v, int s, double px, double py, double pz, double radius)
    {
        double ax = v[s], ay = v[s + 1], az = v[s + 2];
        double bx = v[s + 7], by = v[s + 8], bz = v[s + 9];
        double cx = v[s + 14], cy = v[s + 15], cz = v[s + 16];
        // Almost every triangle is far: its box settles that without the exact test.
        if (Math.Min(ax, Math.Min(bx, cx)) - px > radius || px - Math.Max(ax, Math.Max(bx, cx)) > radius ||
            Math.Min(ay, Math.Min(by, cy)) - py > radius || py - Math.Max(ay, Math.Max(by, cy)) > radius ||
            Math.Min(az, Math.Min(bz, cz)) - pz > radius || pz - Math.Max(az, Math.Max(bz, cz)) > radius)
            return false;
        return DistanceSquared(px - ax, py - ay, pz - az, bx - ax, by - ay, bz - az, cx - ax, cy - ay, cz - az)
            < radius * radius;
    }

    /// <summary>Squared distance of p to the triangle (0, b, c).</summary>
    private static double DistanceSquared(double px, double py, double pz,
        double bx, double by, double bz, double cx, double cy, double cz)
    {
        double d1 = bx * px + by * py + bz * pz, d2 = cx * px + cy * py + cz * pz;
        if (d1 <= 0 && d2 <= 0) return Length(0, 0);
        double bb = bx * bx + by * by + bz * bz, bc = bx * cx + by * cy + bz * cz, cc = cx * cx + cy * cy + cz * cz;
        double d3 = d1 - bb, d4 = d2 - bc;
        if (d3 >= 0 && d4 <= d3) return Length(1, 0);
        double d5 = d1 - bc, d6 = d2 - cc;
        if (d6 >= 0 && d5 <= d6) return Length(0, 1);
        double vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return Length(d1 / (d1 - d3), 0);
        double vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return Length(0, d2 / (d2 - d6));
        double va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
        {
            double edge = (d4 - d3) / (d4 - d3 + (d5 - d6));
            return Length(1 - edge, edge);
        }
        double sum = va + vb + vc;
        if (sum == 0) return Length(0, 0);
        return Length(vb / sum, vc / sum);

        double Length(double s, double t)
        {
            double x = px - bx * s - cx * t, y = py - by * s - cy * t, z = pz - bz * s - cz * t;
            return x * x + y * y + z * z;
        }
    }
}
