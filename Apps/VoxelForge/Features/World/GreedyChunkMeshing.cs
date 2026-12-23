using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;
public partial class MainWindow
{
    private static bool HasMicroRun(ulong[] row, int start, int length)
    {
        for (int offset = 0; offset < length; offset++)
        {
            int x = start + offset;
            if ((row[x >> 6] & (1UL << (x & 63))) == 0) return false;
        }
        return true;
    }

    private static ulong[] CreateMicroRunMask(int start, int length)
    {
        var mask = new ulong[4];
        for (int offset = 0; offset < length; offset++)
        {
            int x = start + offset;
            mask[x >> 6] |= 1UL << (x & 63);
        }
        return mask;
    }

    private static GreedyQuad CreateGreedyQuad(int face, int plane, int u, int v, int width, int height)
    {
        Point3D p0, p1, p2, p3;
        Vector3D normal;
        switch (face)
        {
            case 0:
                p0 = new(u, plane, v); p1 = new(u, plane, v + height);
                p2 = new(u + width, plane, v + height); p3 = new(u + width, plane, v);
                normal = new(0, 1, 0); break;
            case 1:
                p0 = new(u, plane, v + height); p1 = new(u, plane, v);
                p2 = new(u + width, plane, v); p3 = new(u + width, plane, v + height);
                normal = new(0, -1, 0); break;
            case 2:
                p0 = new(plane, v, u); p1 = new(plane, v + height, u);
                p2 = new(plane, v + height, u + width); p3 = new(plane, v, u + width);
                normal = new(1, 0, 0); break;
            case 3:
                p0 = new(plane, v, u + width); p1 = new(plane, v + height, u + width);
                p2 = new(plane, v + height, u); p3 = new(plane, v, u);
                normal = new(-1, 0, 0); break;
            case 4:
                p0 = new(u, v, plane); p1 = new(u + width, v, plane);
                p2 = new(u + width, v + height, plane); p3 = new(u, v + height, plane);
                normal = new(0, 0, 1); break;
            default:
                p0 = new(u + width, v, plane); p1 = new(u, v, plane);
                p2 = new(u, v + height, plane); p3 = new(u + width, v + height, plane);
                normal = new(0, 0, -1); break;
        }

        Point uv0, uv1, uv2, uv3;
        switch (face)
        {
            case 0:
            case 2:
                uv0 = new(0, 0); uv1 = new(0, height); uv2 = new(width, height); uv3 = new(width, 0); break;
            case 1:
                uv0 = new(0, height); uv1 = new(0, 0); uv2 = new(width, 0); uv3 = new(width, height); break;
            case 3:
                uv0 = new(width, 0); uv1 = new(width, height); uv2 = new(0, height); uv3 = new(0, 0); break;
            case 4:
                uv0 = new(0, 0); uv1 = new(width, 0); uv2 = new(width, height); uv3 = new(0, height); break;
            default:
                uv0 = new(width, 0); uv1 = new(0, 0); uv2 = new(0, height); uv3 = new(width, height); break;
        }
        return new GreedyQuad(p0, p1, p2, p3, normal, uv0, uv1, uv2, uv3);
    }

    private static void ComputeGreedyCornerAo(
        GreedyQuad quad, int face, RenderChunkKey key, byte[] occupancy, Span<float> cornerAo)
    {
        // The face-axis mapping and quad bounds are invariant across all four corners.
        // Compute them once instead of repeating four point scans per quad.
        int normalAxis = face switch { 2 or 3 => 0, 0 or 1 => 1, _ => 2 };
        int uAxis = face is 2 or 3 ? 2 : 0;
        int vAxis = face is 0 or 1 ? 2 : 1;
        double minU = double.PositiveInfinity, minV = double.PositiveInfinity;
        for (int i = 0; i < 4; i++)
        {
            Point3D quadPoint = quad.GetPoint(i);
            double u = PointAxisValue(quadPoint, uAxis);
            double v = PointAxisValue(quadPoint, vAxis);
            if (u < minU) minU = u;
            if (v < minV) minV = v;
        }

        Vector3D normal = face switch
        {
            0 => new Vector3D(0, 1, 0), 1 => new Vector3D(0, -1, 0),
            2 => new Vector3D(1, 0, 0), 3 => new Vector3D(-1, 0, 0),
            4 => new Vector3D(0, 0, 1), _ => new Vector3D(0, 0, -1)
        };

        for (int corner = 0; corner < 4; corner++)
        {
            Point3D point = quad.GetPoint(corner);
            int signU = Math.Abs(PointAxisValue(point, uAxis) - minU) < 0.0001 ? -1 : 1;
            int signV = Math.Abs(PointAxisValue(point, vAxis) - minV) < 0.0001 ? -1 : 1;
            int localNormal = (int)Math.Floor(PointAxisValue(point, normalAxis) + VectorAxisValue(normal, normalAxis) * 0.001);
            int localU = (int)Math.Floor(PointAxisValue(point, uAxis) + (signU < 0 ? 0.001 : -0.001));
            int localV = (int)Math.Floor(PointAxisValue(point, vAxis) + (signV < 0 ? 0.001 : -0.001));
            int baseX = (normalAxis == 0 ? localNormal : uAxis == 0 ? localU : localV);
            int baseY = (normalAxis == 1 ? localNormal : uAxis == 1 ? localU : localV);
            int baseZ = (normalAxis == 2 ? localNormal : uAxis == 2 ? localU : localV);
            bool sideU = IsChunkOccupied(occupancy,
                baseX + (uAxis == 0 ? signU : 0),
                baseY + (uAxis == 1 ? signU : 0),
                baseZ + (uAxis == 2 ? signU : 0));
            bool sideV = IsChunkOccupied(occupancy,
                baseX + (vAxis == 0 ? signV : 0),
                baseY + (vAxis == 1 ? signV : 0),
                baseZ + (vAxis == 2 ? signV : 0));
            bool cornerOccupied = IsChunkOccupied(occupancy,
                baseX + (uAxis == 0 ? signU : 0) + (vAxis == 0 ? signV : 0),
                baseY + (uAxis == 1 ? signU : 0) + (vAxis == 1 ? signV : 0),
                baseZ + (uAxis == 2 ? signU : 0) + (vAxis == 2 ? signV : 0));
            float value = sideU && sideV
                ? 0.60f
                : 1.0f - (sideU ? 0.13f : 0f) - (sideV ? 0.13f : 0f) - (cornerOccupied ? 0.18f : 0f);
            cornerAo[corner] = Math.Clamp(value, 0.55f, 1f);
        }
    }

    private static Cell OffsetCell(Cell cell, int axis, int amount) => axis switch
    {
        0 => cell with { X = cell.X + amount },
        1 => cell with { Y = cell.Y + amount },
        _ => cell with { Z = cell.Z + amount }
    };

    private static double PointAxisValue(Point3D point, int axis) => axis switch { 0 => point.X, 1 => point.Y, _ => point.Z };
    private static double VectorAxisValue(Vector3D vector, int axis) => axis switch { 0 => vector.X, 1 => vector.Y, _ => vector.Z };

}
