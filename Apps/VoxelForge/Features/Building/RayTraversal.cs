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

internal static class RayBoundaryRules
{
    public static Vector3D ResolveNormal(
        bool crossedX, bool crossedY, bool crossedZ, Vector3D direction)
    {
        double x = Math.Abs(direction.X);
        double y = Math.Abs(direction.Y);
        double z = Math.Abs(direction.Z);

        if (crossedX && (!crossedY || x >= y) && (!crossedZ || x >= z))
            return new Vector3D(-Math.Sign(direction.X), 0, 0);
        if (crossedY && (!crossedZ || y >= z))
            return new Vector3D(0, -Math.Sign(direction.Y), 0);
        if (crossedZ)
            return new Vector3D(0, 0, -Math.Sign(direction.Z));
        return new Vector3D();
    }
}

public partial class MainWindow
{
    private Ray3D? GetRay(Point point)
    {
        double viewportWidth = RendererViewportWidthDip;
        double viewportHeight = RendererViewportHeightDip;
        if (CurrentCamera is not Camera camera || viewportWidth <= 0 || viewportHeight <= 0) return null;
        if (camera is PerspectiveCamera perspective)
        {
            var look = perspective.LookDirection; look.Normalize();
            var up = perspective.UpDirection; up.Normalize();
            var right = Vector3D.CrossProduct(look, up);
            if (right.LengthSquared < 1e-8) right = new Vector3D(Math.Cos(_yaw), 0, -Math.Sin(_yaw));
            right.Normalize();
            var trueUp = Vector3D.CrossProduct(right, look);
            if (trueUp.LengthSquared < 1e-8) trueUp = new Vector3D(0, 0, -1);
            trueUp.Normalize();
            double aspect = viewportWidth / viewportHeight;
            double scale = Math.Tan(perspective.FieldOfView * Math.PI / 360.0);
            double nx = (point.X / viewportWidth) * 2 - 1;
            double ny = 1 - (point.Y / viewportHeight) * 2;
            // WPF FieldOfView is horizontal. The corresponding vertical tangent is tanH / aspect.
            var direction = look + right * (nx * scale) + trueUp * (ny * scale / aspect);
            direction.Normalize();
            return new Ray3D(perspective.Position, direction);
        }
        if (camera is OrthographicCamera orthographic)
        {
            var look = orthographic.LookDirection; look.Normalize();
            var up = orthographic.UpDirection; up.Normalize();
            var right = Vector3D.CrossProduct(look, up);
            if (right.LengthSquared < 1e-8) right = new Vector3D(Math.Cos(_yaw), 0, -Math.Sin(_yaw));
            right.Normalize();
            var trueUp = Vector3D.CrossProduct(right, look);
            if (trueUp.LengthSquared < 1e-8) trueUp = new Vector3D(0, 0, -1);
            trueUp.Normalize();
            double nx = (point.X / viewportWidth) * 2 - 1;
            double ny = 1 - (point.Y / viewportHeight) * 2;
            double aspect = viewportWidth / viewportHeight;
            var origin = orthographic.Position + right * (nx * orthographic.Width / 2) + trueUp * (ny * orthographic.Width / (2 * aspect));
            return new Ray3D(origin, look);
        }
        return null;
    }

    private static bool ClipRaySlab(
        double origin, double direction, double minimum, double maximum,
        Vector3D minimumNormal, Vector3D maximumNormal,
        ref double enter, ref double exit, ref Vector3D enterNormal)
    {
        if (Math.Abs(direction) < 1e-12)
            return origin >= minimum && origin <= maximum;

        double tMinimum = (minimum - origin) / direction;
        double tMaximum = (maximum - origin) / direction;
        Vector3D nearNormal = minimumNormal;
        if (tMinimum > tMaximum)
        {
            (tMinimum, tMaximum) = (tMaximum, tMinimum);
            nearNormal = maximumNormal;
        }
        if (tMinimum > enter)
        {
            enter = tMinimum;
            enterNormal = nearNormal;
        }
        exit = Math.Min(exit, tMaximum);
        return enter <= exit;
    }

    private double GetEditorRayTraceReachBlocks()
    {
        // Raycasts originate at the active camera, so their infinite range must
        // match the renderer's camera-centered chunk distance exactly.
        return Math.Clamp(EffectiveRenderDistanceBlocks, 1.0, 2048.0);
    }

    private bool HasPickableCellsInChunk(RenderChunkKey key, bool includeSmallBlocks)
    {
        if (_cellsByChunk.TryGetValue(key, out List<RleVoxelSpan>? fullSpans) &&
            fullSpans.Any(span => span.Length > 0))
            return true;
        return includeSmallBlocks &&
            _smallCellsByChunk.TryGetValue(key, out HashSet<MicroCell>? microCells) &&
            microCells.Count > 0;
    }

    private static double GetNextChunkBoundaryTime(
        int coordinate, int step, double firstBoundaryTime, double boundaryDelta, int chunkSize)
    {
        if (step == 0) return double.PositiveInfinity;
        int local = coordinate & (chunkSize - 1);
        int crossings = step > 0 ? chunkSize - local : local + 1;
        return firstBoundaryTime + (crossings - 1) * boundaryDelta;
    }

    private static bool TrySkipUnoccupiedPickChunk(
        CollisionOccupancyMap occupancy, Point3D origin, RenderChunkKey key, Vector3D direction,
        CollisionOccupancyMap? blockOccupancy,
        ref int x, ref int y, ref int z,
        int stepX, int stepY, int stepZ,
        double deltaX, double deltaY, double deltaZ,
        ref double maxX, ref double maxY, ref double maxZ,
        ref double currentT, double exit, double traceReach,
        int chunkSize, out Vector3D entryNormal)
    {
        entryNormal = new Vector3D();
        double chunkX = GetNextChunkBoundaryTime(x, stepX, maxX, deltaX, chunkSize);
        double chunkY = GetNextChunkBoundaryTime(y, stepY, maxY, deltaY, chunkSize);
        double chunkZ = GetNextChunkBoundaryTime(z, stepZ, maxZ, deltaZ, chunkSize);
        double chunkExit = Math.Min(chunkX, Math.Min(chunkY, chunkZ));
        if (!double.IsFinite(chunkExit) ||
            chunkExit <= currentT + 1e-10 ||
            chunkExit > exit + 1e-7 ||
            chunkExit > traceReach + 1e-7)
            return false;

        Point3D segmentEnd = origin + direction * Math.Max(currentT, chunkExit - 1e-7);
        int chunkMinX = key.X * chunkSize;
        int chunkMinY = key.Y * chunkSize;
        int chunkMinZ = key.Z * chunkSize;
        int chunkMaxX = chunkMinX + chunkSize - 1;
        int chunkMaxY = chunkMinY + chunkSize - 1;
        int chunkMaxZ = chunkMinZ + chunkSize - 1;
        int endX = (int)Math.Floor(segmentEnd.X);
        int endY = (int)Math.Floor(segmentEnd.Y);
        int endZ = (int)Math.Floor(segmentEnd.Z);
        var min = new Cell(
            Math.Clamp(Math.Min(x, endX), chunkMinX, chunkMaxX),
            Math.Clamp(Math.Min(y, endY), chunkMinY, chunkMaxY),
            Math.Clamp(Math.Min(z, endZ), chunkMinZ, chunkMaxZ));
        var max = new Cell(
            Math.Clamp(Math.Max(x, endX), chunkMinX, chunkMaxX),
            Math.Clamp(Math.Max(y, endY), chunkMinY, chunkMaxY),
            Math.Clamp(Math.Max(z, endZ), chunkMinZ, chunkMaxZ));
        if (occupancy.IntersectsOccupiedBox(min, max))
            return false;
        if (blockOccupancy is not null && blockOccupancy.IntersectsOccupiedBox(
            new Cell(FloorDiv16(min.X), FloorDiv16(min.Y), FloorDiv16(min.Z)),
            new Cell(FloorDiv16(max.X), FloorDiv16(max.Y), FloorDiv16(max.Z))))
            return false;

        return true;
    }

    private static bool TrySkipEmptyPickChunk(
        ref int x, ref int y, ref int z,
        int stepX, int stepY, int stepZ,
        double deltaX, double deltaY, double deltaZ,
        ref double maxX, ref double maxY, ref double maxZ,
        ref double currentT, double exit, double traceReach,
        int chunkSize, Vector3D direction, out Vector3D entryNormal)
    {
        entryNormal = new Vector3D();
        double chunkX = GetNextChunkBoundaryTime(x, stepX, maxX, deltaX, chunkSize);
        double chunkY = GetNextChunkBoundaryTime(y, stepY, maxY, deltaY, chunkSize);
        double chunkZ = GetNextChunkBoundaryTime(z, stepZ, maxZ, deltaZ, chunkSize);
        double chunkExit = Math.Min(chunkX, Math.Min(chunkY, chunkZ));

        if (!double.IsFinite(chunkExit) ||
            chunkExit <= currentT + 1e-10 ||
            chunkExit > exit + 1e-7 ||
            chunkExit > traceReach + 1e-7)
            return false;

        const double tieEpsilon = 1e-9;
        int crossedX = 0, crossedY = 0, crossedZ = 0;
        while (stepX != 0 && maxX <= chunkExit + tieEpsilon && crossedX < chunkSize)
        {
            x += stepX;
            maxX += deltaX;
            crossedX++;
        }
        while (stepY != 0 && maxY <= chunkExit + tieEpsilon && crossedY < chunkSize)
        {
            y += stepY;
            maxY += deltaY;
            crossedY++;
        }
        while (stepZ != 0 && maxZ <= chunkExit + tieEpsilon && crossedZ < chunkSize)
        {
            z += stepZ;
            maxZ += deltaZ;
            crossedZ++;
        }

        entryNormal = RayBoundaryRules.ResolveNormal(
            Math.Abs(chunkX - chunkExit) <= tieEpsilon,
            Math.Abs(chunkY - chunkExit) <= tieEpsilon,
            Math.Abs(chunkZ - chunkExit) <= tieEpsilon,
            direction);

        currentT = chunkExit;
        return true;
    }

}
