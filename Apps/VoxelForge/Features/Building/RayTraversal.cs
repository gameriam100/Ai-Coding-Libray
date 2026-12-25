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
        if (!includeSmallBlocks) return false;
        if (_smallCellsByChunk.TryGetValue(key, out HashSet<MicroCell>? microCells) &&
            microCells.Count > 0 &&
            _hierarchicalVoxelWorld.IntersectsOccupiedCells(
                VoxelResolution.MicroVoxel,
                microCells.Select(static cell => (cell.X, cell.Y, cell.Z))))
            return true;

        // Compressed descriptor-only pages are pickable even before copy-on-write
        // materialization creates entries in the per-render-chunk cell index.
        // Keep the descriptor bounds as candidates without expanding them.
        return _smallVoxels.HasCompressedRegionIn(GetMicroRenderChunkBounds(key));
    }

    /// <summary>
    /// Traces only the segment inside one parent block against its custom 16³
    /// occupancy. This makes regular block-mode picking respect custom cut-outs
    /// without changing the block-sized placement coordinate returned to tools.
    /// </summary>
    private static bool TryHitCustomBlockShape(
        bool[] occupancy,
        Cell blockCell,
        Point3D rayOrigin,
        Vector3D rayDirection,
        double segmentEnter,
        double segmentExit,
        Vector3D entryNormal,
        out double hitTime,
        out Vector3D hitNormal)
    {
        hitTime = 0;
        hitNormal = new Vector3D();
        if (occupancy.Length != RayVoxelShape.VoxelCount)
            return false;

        const double startEpsilon = 1e-7;
        Point3D start = rayOrigin + rayDirection * (segmentEnter + startEpsilon);
        int x = Math.Clamp((int)Math.Floor((start.X - blockCell.X) * 16.0), 0, 15);
        int y = Math.Clamp((int)Math.Floor((start.Y - blockCell.Y) * 16.0), 0, 15);
        int z = Math.Clamp((int)Math.Floor((start.Z - blockCell.Z) * 16.0), 0, 15);
        int stepX = Math.Sign(rayDirection.X);
        int stepY = Math.Sign(rayDirection.Y);
        int stepZ = Math.Sign(rayDirection.Z);
        double deltaX = stepX == 0 ? double.PositiveInfinity : Math.Abs(1.0 / (rayDirection.X * 16.0));
        double deltaY = stepY == 0 ? double.PositiveInfinity : Math.Abs(1.0 / (rayDirection.Y * 16.0));
        double deltaZ = stepZ == 0 ? double.PositiveInfinity : Math.Abs(1.0 / (rayDirection.Z * 16.0));
        double maxX = stepX > 0
            ? (blockCell.X + (x + 1) / 16.0 - rayOrigin.X) / rayDirection.X
            : stepX < 0
                ? (blockCell.X + x / 16.0 - rayOrigin.X) / rayDirection.X
                : double.PositiveInfinity;
        double maxY = stepY > 0
            ? (blockCell.Y + (y + 1) / 16.0 - rayOrigin.Y) / rayDirection.Y
            : stepY < 0
                ? (blockCell.Y + y / 16.0 - rayOrigin.Y) / rayDirection.Y
                : double.PositiveInfinity;
        double maxZ = stepZ > 0
            ? (blockCell.Z + (z + 1) / 16.0 - rayOrigin.Z) / rayDirection.Z
            : stepZ < 0
                ? (blockCell.Z + z / 16.0 - rayOrigin.Z) / rayDirection.Z
                : double.PositiveInfinity;

        double currentT = segmentEnter;
        Vector3D normal = entryNormal;
        for (int step = 0; step < 48; step++)
        {
            if ((uint)x >= 16 || (uint)y >= 16 || (uint)z >= 16 ||
                currentT > segmentExit + 1e-7)
                break;

            int index = x + 16 * (z + 16 * y);
            if (occupancy[index])
            {
                if (normal.LengthSquared < 1e-8)
                {
                    if (Math.Abs(rayDirection.Y) >= Math.Abs(rayDirection.X) &&
                        Math.Abs(rayDirection.Y) >= Math.Abs(rayDirection.Z))
                        normal = new Vector3D(0, -Math.Sign(rayDirection.Y), 0);
                    else if (Math.Abs(rayDirection.X) >= Math.Abs(rayDirection.Z))
                        normal = new Vector3D(-Math.Sign(rayDirection.X), 0, 0);
                    else
                        normal = new Vector3D(0, 0, -Math.Sign(rayDirection.Z));
                }

                hitTime = currentT;
                hitNormal = normal;
                return true;
            }

            double nextT = Math.Min(maxX, Math.Min(maxY, maxZ));
            if (!double.IsFinite(nextT) ||
                nextT >= segmentExit - 1e-9)
                break;

            const double tieEpsilon = 1e-9;
            bool crossedX = Math.Abs(maxX - nextT) <= tieEpsilon;
            bool crossedY = Math.Abs(maxY - nextT) <= tieEpsilon;
            bool crossedZ = Math.Abs(maxZ - nextT) <= tieEpsilon;
            if (!crossedX && !crossedY && !crossedZ)
                break;

            if (crossedX) { x += stepX; maxX += deltaX; }
            if (crossedY) { y += stepY; maxY += deltaY; }
            if (crossedZ) { z += stepZ; maxZ += deltaZ; }
            var boundaryNormal = BuildInteractionRules.ResolveRayBoundaryNormal(
                crossedX, crossedY, crossedZ,
                rayDirection.X, rayDirection.Y, rayDirection.Z);
            normal = new Vector3D(boundaryNormal.X, boundaryNormal.Y, boundaryNormal.Z);
            currentT = nextT;
        }

        return false;
    }

    /// <summary>
    /// Resolves one 1/16-block picking cell through the canonical whole-block
    /// and microvoxel layers. Custom block occupancy is tested at the matching
    /// local 16³ coordinate, so a custom shape does not behave like a solid cube.
    /// </summary>
    private bool IsCanonicalMicrocellOccupied(MicroCell micro, Cell parentBlock)
    {
        if (!InMicroBounds(micro))
            return false;

        if (_hierarchicalVoxelWorld.IsOccupied(
            VoxelResolution.MicroVoxel, micro.X, micro.Y, micro.Z))
            return true;

        if (!_hierarchicalVoxelWorld.TryGetMaterial(
            VoxelResolution.WholeBlock,
            parentBlock.X, parentBlock.Y, parentBlock.Z,
            out ushort blockMaterial))
            return false;

        BlockDefinition block = _materials.GetBlock(blockMaterial);
        if (block.CustomShapeVoxels is not { Length: RayVoxelShape.VoxelCount } shape)
            return true;

        int localX = micro.X & 15;
        int localY = micro.Y & 15;
        int localZ = micro.Z & 15;
        int index = localX + 16 * (localZ + 16 * localY);
        return shape[index];
    }

    private static double GetNextChunkBoundaryTime(
        int coordinate, int step, double firstBoundaryTime, double boundaryDelta, int chunkSize)
    {
        if (step == 0) return double.PositiveInfinity;
        int local = coordinate & (chunkSize - 1);
        int crossings = step > 0 ? chunkSize - local : local + 1;
        return firstBoundaryTime + (crossings - 1) * boundaryDelta;
    }

    /// <summary>
    /// Advances through an empty 64³, 8³, or 2³ hierarchy cell in one DDA step.
    /// The caller only supplies a level after the canonical hierarchy has proven
    /// that the entire aligned cell is empty.
    /// </summary>
    internal static bool TrySkipEmptyHierarchyCell(
        int stepCells,
        Point3D origin,
        Vector3D direction,
        ref int x, ref int y, ref int z,
        int stepX, int stepY, int stepZ,
        ref double maxX, ref double maxY, ref double maxZ,
        double exit, double traceReach,
        ref double currentT,
        out Vector3D entryNormal)
    {
        entryNormal = new Vector3D();
        if (stepCells is not (2 or 8 or 64))
            return false;

        int groupX = x & ~(stepCells - 1);
        int groupY = y & ~(stepCells - 1);
        int groupZ = z & ~(stepCells - 1);
        double boundaryX = stepX > 0 ? groupX + stepCells
            : stepX < 0 ? groupX : double.NaN;
        double boundaryY = stepY > 0 ? groupY + stepCells
            : stepY < 0 ? groupY : double.NaN;
        double boundaryZ = stepZ > 0 ? groupZ + stepCells
            : stepZ < 0 ? groupZ : double.NaN;
        double tX = double.IsNaN(boundaryX) ? double.PositiveInfinity
            : (boundaryX - origin.X) / direction.X;
        double tY = double.IsNaN(boundaryY) ? double.PositiveInfinity
            : (boundaryY - origin.Y) / direction.Y;
        double tZ = double.IsNaN(boundaryZ) ? double.PositiveInfinity
            : (boundaryZ - origin.Z) / direction.Z;
        double groupExit = Math.Min(tX, Math.Min(tY, tZ));
        if (!double.IsFinite(groupExit) ||
            groupExit <= currentT + 1e-10 ||
            groupExit > exit + 1e-7 ||
            groupExit > traceReach + 1e-7)
            return false;

        const double tieEpsilon = 1e-9;
        bool crossedX = Math.Abs(tX - groupExit) <= tieEpsilon;
        bool crossedY = Math.Abs(tY - groupExit) <= tieEpsilon;
        bool crossedZ = Math.Abs(tZ - groupExit) <= tieEpsilon;
        if (!crossedX && !crossedY && !crossedZ)
            return false;

        Point3D nextPoint = origin + direction * (groupExit + 1e-7);
        x = (int)Math.Floor(nextPoint.X);
        y = (int)Math.Floor(nextPoint.Y);
        z = (int)Math.Floor(nextPoint.Z);
        maxX = stepX > 0 ? (x + 1 - origin.X) / direction.X
            : stepX < 0 ? (x - origin.X) / direction.X : double.PositiveInfinity;
        maxY = stepY > 0 ? (y + 1 - origin.Y) / direction.Y
            : stepY < 0 ? (y - origin.Y) / direction.Y : double.PositiveInfinity;
        maxZ = stepZ > 0 ? (z + 1 - origin.Z) / direction.Z
            : stepZ < 0 ? (z - origin.Z) / direction.Z : double.PositiveInfinity;

        var normal = BuildInteractionRules.ResolveRayBoundaryNormal(
            crossedX, crossedY, crossedZ, direction.X, direction.Y, direction.Z);
        entryNormal = new Vector3D(normal.X, normal.Y, normal.Z);
        currentT = groupExit;
        return true;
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

        var boundaryNormal = BuildInteractionRules.ResolveRayBoundaryNormal(
            Math.Abs(chunkX - chunkExit) <= tieEpsilon,
            Math.Abs(chunkY - chunkExit) <= tieEpsilon,
            Math.Abs(chunkZ - chunkExit) <= tieEpsilon,
            direction.X, direction.Y, direction.Z);
        entryNormal = new Vector3D(boundaryNormal.X, boundaryNormal.Y, boundaryNormal.Z);

        currentT = chunkExit;
        return true;
    }

}
