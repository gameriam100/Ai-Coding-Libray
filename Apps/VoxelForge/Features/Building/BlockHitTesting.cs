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
    private (HitInfo Hit, Vector3D Face)? _lastAim;

    /// <summary>
    /// What the pointer aims at. Preview and edits all ask here, so that both keep the same
    /// cell while the aim is on the seam to the next one.
    /// </summary>
    private HitInfo? GetHit(Point point)
    {
        HitInfo? hit = _smallBlocksMode && !BuildModeRules.IsConnectedBlocksMode(_editorMode)
            ? GetSmallBlockHit(point) : GetBlockHit(point);
        if (GetRay(point) is not { } ray || ray.Direction.LengthSquared < 1e-12) return hit;
        Vector3D direction = ray.Direction;
        direction.Normalize();
        if (HeldAim(ray.Origin, direction, hit) is HitInfo held) return held;
        _lastAim = hit is null ? null : (hit, ResolveHitFaceNormal(hit, direction));
        return hit;
    }

    private HitInfo? HeldAim(Point3D origin, Vector3D direction, HitInfo? hit)
    {
        if (_lastAim is not ({ } last, Vector3D face) ||
            (last.SmallCell is null) == (_smallBlocksMode && !BuildModeRules.IsConnectedBlocksMode(_editorMode)))
            return null;
        int axis = DominantAxis(face), sign = VectorAxisValue(face, axis) < 0 ? -1 : 1;
        // Same cell and face: nothing to hold.
        if (hit is not null && hit.Cell == last.Cell && hit.SmallCell == last.SmallCell && hit.IsFloor == last.IsFloor &&
            VectorAxisValue(ResolveHitFaceNormal(hit, direction), axis) * sign > 0.5)
            return null;
        // What was aimed at must still be there.
        if (!last.IsFloor && (last.SmallCell is { } micro
                ? !IsCanonicalMicrocellOccupied(micro, last.Cell) : !_voxels.ContainsKey(last.Cell)))
            return null;
        double size = last.SmallCell is null ? 1.0 : 1.0 / 16.0;
        Span<int> cell = last.SmallCell is { } small ? [small.X, small.Y, small.Z] : [last.Cell.X, last.Cell.Y, last.Cell.Z];
        Span<double> at = [last.Point.X, last.Point.Y, last.Point.Z];
        double u = cell[(axis + 1) % 3] * size, v = cell[(axis + 2) % 3] * size;
        double reach = BuildViewModeRules.Reach(_buildViewMode, _infiniteRange || _twoDMode,
            _blockRange, GetEditorRayTraceReachBlocks());
        if (!AimRules.KeepsFace(origin.X, origin.Y, origin.Z, direction.X, direction.Y, direction.Z,
                axis, sign, at[axis], u, v, size, hit?.Distance ?? double.PositiveInfinity, reach, out double t))
            return null;
        Point3D where = origin + direction * t;
        Span<double> inside = [where.X, where.Y, where.Z];
        inside[(axis + 1) % 3] = Math.Clamp(inside[(axis + 1) % 3], u + 1e-6, u + size - 1e-6);
        inside[(axis + 2) % 3] = Math.Clamp(inside[(axis + 2) % 3], v + 1e-6, v + size - 1e-6);
        return last with { Point = new Point3D(inside[0], inside[1], inside[2]), Distance = t };
    }

    private HitInfo? GetBlockHit(Point point, double? within = null)
    {
        var ray = GetRay(point);
        if (ray is null) return null;

        Point3D origin = ray.Value.Origin;
        Vector3D direction = ray.Value.Direction;
        if (direction.LengthSquared < 1e-12) return null;
        direction.Normalize();

        // An empty ray must not walk thousands of blocks through the voxel store.
        // The editor can still reach the full visible world plus its camera offset.
        double reach = within ?? BuildViewModeRules.Reach(_buildViewMode, _infiniteRange || _twoDMode,
            _blockRange, GetEditorRayTraceReachBlocks());
        HitInfo? blockHit = null;
        double enter = double.NegativeInfinity;
        double exit = reach;
        Vector3D enterNormal = new();

        bool intersectsWorld =
            ClipRaySlab(origin.Y, direction.Y, 0, WorldHeight, new Vector3D(0, -1, 0), new Vector3D(0, 1, 0), ref enter, ref exit, ref enterNormal) &&
            exit >= 0;

        if (intersectsWorld)
        {
            bool startsInsideWorld = origin.Y >= 0 && origin.Y < WorldHeight;
            if (startsInsideWorld) enterNormal = new Vector3D();
            double currentT = Math.Max(0, enter);
            Point3D startPoint = origin + direction * (currentT + 1e-7);
            int x = (int)Math.Floor(startPoint.X);
            int y = (int)Math.Floor(startPoint.Y);
            int z = (int)Math.Floor(startPoint.Z);
            int stepX = Math.Sign(direction.X), stepY = Math.Sign(direction.Y), stepZ = Math.Sign(direction.Z);
            double deltaX = stepX == 0 ? double.PositiveInfinity : Math.Abs(1.0 / direction.X);
            double deltaY = stepY == 0 ? double.PositiveInfinity : Math.Abs(1.0 / direction.Y);
            double deltaZ = stepZ == 0 ? double.PositiveInfinity : Math.Abs(1.0 / direction.Z);
            double maxX = stepX > 0 ? (x + 1 - origin.X) / direction.X : stepX < 0 ? (x - origin.X) / direction.X : double.PositiveInfinity;
            double maxY = stepY > 0 ? (y + 1 - origin.Y) / direction.Y : stepY < 0 ? (y - origin.Y) / direction.Y : double.PositiveInfinity;
            double maxZ = stepZ > 0 ? (z + 1 - origin.Z) / direction.Z : stepZ < 0 ? (z - origin.Z) / direction.Z : double.PositiveInfinity;
            Vector3D normal = enterNormal;
            double traceReach = reach;
            int maxSteps = (int)Math.Clamp(Math.Ceiling(traceReach * 3.0) + 32.0, 64.0, 8192.0);
            for (int step = 0; step < maxSteps && currentT <= exit + 1e-7 && currentT <= traceReach; step++)
            {
                var cell = new Cell(x, y, z);
                // The canonical CPU hierarchy determines whether this ray can
                // skip a complete 64³, 8³, or 2³ cell. Fine material is fetched
                // only when the containing 2³ group is known to be occupied.
                int hierarchyStep = _hierarchicalVoxelWorld.GetTraversalStepSize(
                    VoxelResolution.WholeBlock, x, y, z, out ushort materialId);
                if (hierarchyStep > 1 &&
                    TrySkipEmptyHierarchyCell(
                        hierarchyStep, origin, direction,
                        ref x, ref y, ref z, stepX, stepY, stepZ,
                        ref maxX, ref maxY, ref maxZ, exit, traceReach,
                        ref currentT, out Vector3D skippedNormal))
                {
                    normal = skippedNormal;
                    continue;
                }

                if (hierarchyStep == 1 && materialId != 0)
                {
                    BlockDefinition hitBlock = _materials.GetBlock(materialId);
                    double hitTime = currentT;
                    Vector3D hitNormal = normal;
                    bool occupiedSurface;
                    if (hitBlock.CustomShapeVoxels is { Length: RayShapeData.VoxelCount } customShape)
                    {
                        occupiedSurface = TryHitCustomBlockShape(
                            customShape, cell, origin, direction, currentT,
                            Math.Min(maxX, Math.Min(maxY, maxZ)), normal,
                            out hitTime, out hitNormal);
                    }
                    else
                    {
                        occupiedSurface = true;
                        if (hitNormal.LengthSquared < 1e-8)
                        {
                            if (Math.Abs(direction.Y) >= Math.Abs(direction.X) &&
                                Math.Abs(direction.Y) >= Math.Abs(direction.Z))
                                hitNormal = new Vector3D(0, -Math.Sign(direction.Y), 0);
                            else if (Math.Abs(direction.X) >= Math.Abs(direction.Z))
                                hitNormal = new Vector3D(-Math.Sign(direction.X), 0, 0);
                            else
                                hitNormal = new Vector3D(0, 0, -Math.Sign(direction.Z));
                        }
                    }

                    if (occupiedSurface)
                    {
                        blockHit = new HitInfo(
                            cell, hitNormal, origin + direction * hitTime, false, hitTime);
                        break;
                    }
                }

                // Advance through the nearest voxel boundary. This is a constant-time dictionary lookup per crossed cell,
                // instead of asking WPF to ray-test every rendered mesh on every mouse movement.
                double nearestBoundary = Math.Min(maxX, Math.Min(maxY, maxZ));
                const double boundaryTieEpsilon = 1e-9;
                bool crossedX = Math.Abs(maxX - nearestBoundary) <= boundaryTieEpsilon;
                bool crossedY = Math.Abs(maxY - nearestBoundary) <= boundaryTieEpsilon;
                bool crossedZ = Math.Abs(maxZ - nearestBoundary) <= boundaryTieEpsilon;
                currentT = nearestBoundary;
                if (crossedX) { maxX += deltaX; x += stepX; }
                if (crossedY) { maxY += deltaY; y += stepY; }
                if (crossedZ) { maxZ += deltaZ; z += stepZ; }
                var boundaryNormal = BuildInteractionRules.ResolveRayBoundaryNormal(
                    crossedX, crossedY, crossedZ, direction.X, direction.Y, direction.Z);
                normal = new Vector3D(boundaryNormal.X, boundaryNormal.Y, boundaryNormal.Z);
            }
        }

        // The floor guide is at Y=-0.035; expose it as the placement surface when no voxel is hit first.
        if (Math.Abs(direction.Y) > 1e-12)
        {
            double floorT = (-0.035 - origin.Y) / direction.Y;
            if (floorT >= 0 && floorT <= reach && (blockHit is null || floorT < blockHit.Distance))
            {
                Point3D floorPoint = origin + direction * floorT;
                int floorX = (int)Math.Floor(floorPoint.X);
                int floorZ = (int)Math.Floor(floorPoint.Z);
                if (Math.Abs((long)floorX) <= MaxHorizontalBlockCoordinate && Math.Abs((long)floorZ) <= MaxHorizontalBlockCoordinate)
                    return new HitInfo(new Cell(floorX, 0, floorZ), new Vector3D(0, 1, 0), floorPoint, true, floorT);
            }
        }
        return blockHit;
    }

    private HitInfo? GetSmallBlockHit(Point point)
    {
        var ray = GetRay(point);
        if (ray is null) return null;
        Point3D worldOrigin = ray.Value.Origin;
        Vector3D direction = ray.Value.Direction;
        if (direction.LengthSquared < 1e-12) return null;
        direction.Normalize();
        Point3D origin = new(worldOrigin.X * 16, worldOrigin.Y * 16, worldOrigin.Z * 16);
        double reach = 16.0 * BuildViewModeRules.Reach(_buildViewMode, _infiniteRange || _twoDMode,
            _blockRange, GetEditorRayTraceReachBlocks());
        double enter = double.NegativeInfinity, exit = reach;
        Vector3D enterNormal = new();
        bool intersects =
            ClipRaySlab(origin.Y, direction.Y, 0, WorldHeight * 16, new Vector3D(0, -1, 0), new Vector3D(0, 1, 0), ref enter, ref exit, ref enterNormal) && exit >= 0;
        HitInfo? blockHit = null;
        if (intersects)
        {
            bool startsInside = origin.Y >= 0 && origin.Y < WorldHeight * 16;
            if (startsInside) enterNormal = new Vector3D();
            double currentT = Math.Max(0, enter);
            Point3D start = origin + direction * (currentT + 1e-7);
            int x = (int)Math.Floor(start.X), y = (int)Math.Floor(start.Y), z = (int)Math.Floor(start.Z);
            int sx = Math.Sign(direction.X), sy = Math.Sign(direction.Y), sz = Math.Sign(direction.Z);
            double dx = sx == 0 ? double.PositiveInfinity : Math.Abs(1.0 / direction.X);
            double dy = sy == 0 ? double.PositiveInfinity : Math.Abs(1.0 / direction.Y);
            double dz = sz == 0 ? double.PositiveInfinity : Math.Abs(1.0 / direction.Z);
            double mx = sx > 0 ? (x + 1 - origin.X) / direction.X : sx < 0 ? (x - origin.X) / direction.X : double.PositiveInfinity;
            double my = sy > 0 ? (y + 1 - origin.Y) / direction.Y : sy < 0 ? (y - origin.Y) / direction.Y : double.PositiveInfinity;
            double mz = sz > 0 ? (z + 1 - origin.Z) / direction.Z : sz < 0 ? (z - origin.Z) / direction.Z : double.PositiveInfinity;
            Vector3D normal = enterNormal;
            double traceReach = reach;
            int maxSteps = (int)Math.Clamp(Math.Ceiling(traceReach * 3.0) + 32.0, 128.0, 100000.0);
            RenderChunkKey lastChunkKey = default;
            bool hasLastChunkKey = false;
            bool chunkHasBlocks = false;
            bool chunkHasCompressedRegion = false;
            int microChunkSize = RenderChunkSize * 16;

            for (int step = 0; step < maxSteps && currentT <= exit + 1e-7 && currentT <= traceReach; step++)
            {
                var micro = new MicroCell(x, y, z);
                var blockCell = ToBlockCell(micro);
                RenderChunkKey chunkKey = GetRenderChunkKey(micro);
                if (!hasLastChunkKey || chunkKey != lastChunkKey)
                {
                    lastChunkKey = chunkKey;
                    hasLastChunkKey = true;
                    chunkHasBlocks = HasPickableCellsInChunk(chunkKey, includeSmallBlocks: true);
                    chunkHasCompressedRegion =
                        _smallVoxels.HasCompressedRegionIn(GetMicroRenderChunkBounds(chunkKey));
                }

                // Descriptor-only microvoxel regions are not in the atomic page
                // bitset until materialized. Never use that projection to skip a
                // chunk that still has a compressed source region.
                if (!chunkHasCompressedRegion &&
                    (!chunkHasBlocks ||
                     TrySkipUnoccupiedPickChunk(
                        _microCollisionOccupancy, origin, chunkKey, direction, _collisionOccupancy,
                        ref x, ref y, ref z, sx, sy, sz,
                        dx, dy, dz, ref mx, ref my, ref mz,
                        ref currentT, exit, traceReach, microChunkSize,
                        out Vector3D skippedNormal)))
                {
                    if (TrySkipEmptyPickChunk(
                        ref x, ref y, ref z, sx, sy, sz,
                        dx, dy, dz, ref mx, ref my, ref mz,
                        ref currentT, exit, traceReach, microChunkSize, direction,
                        out skippedNormal))
                    {
                        normal = skippedNormal;
                        continue;
                    }
                }

                if (chunkHasBlocks)
                {
                    // Apply the canonical microvoxel hierarchy to both compressed
                    // descriptor and materialized-page picking. The parent whole-
                    // block AABB guard keeps ordinary/custom blocks on fine traversal.
                    int hierarchyStep = _hierarchicalVoxelWorld.GetTraversalStepSize(
                        VoxelResolution.MicroVoxel, x, y, z, out _);
                    // A proven-empty 64³ micro group can be divided into aligned
                    // 8³ subgroups. This bounds each parent-block check to one
                    // block, so an occupied neighbor elsewhere in the 64³ group
                    // does not disable skipping across the other empty parents.
                    int microStep = Math.Min(hierarchyStep, 8);
                    if (hierarchyStep > 1 &&
                        HierarchicalRayTraversal.IsWholeBlockParentGroupEmpty(
                            _hierarchicalVoxelWorld, x, y, z, microStep) &&
                        TrySkipEmptyHierarchyCell(
                            microStep, origin, direction,
                            ref x, ref y, ref z, sx, sy, sz,
                            ref mx, ref my, ref mz, exit, traceReach,
                            ref currentT, out Vector3D hierarchyNormal))
                    {
                        normal = hierarchyNormal;
                        continue;
                    }
                }

                if (IsCanonicalMicrocellOccupied(micro, blockCell))
                {
                    if (normal.LengthSquared < 1e-8)
                    {
                        if (Math.Abs(direction.Y) >= Math.Abs(direction.X) && Math.Abs(direction.Y) >= Math.Abs(direction.Z)) normal = new Vector3D(0, -Math.Sign(direction.Y), 0);
                        else if (Math.Abs(direction.X) >= Math.Abs(direction.Z)) normal = new Vector3D(-Math.Sign(direction.X), 0, 0);
                        else normal = new Vector3D(0, 0, -Math.Sign(direction.Z));
                    }
                    Point3D hitPoint = worldOrigin + direction * (currentT / 16.0);
                    blockHit = new HitInfo(blockCell, normal, hitPoint, false, currentT / 16.0, micro);
                    break;
                }
                double nearestBoundary = Math.Min(mx, Math.Min(my, mz));
                const double boundaryTieEpsilon = 1e-9;
                bool crossedX = Math.Abs(mx - nearestBoundary) <= boundaryTieEpsilon;
                bool crossedY = Math.Abs(my - nearestBoundary) <= boundaryTieEpsilon;
                bool crossedZ = Math.Abs(mz - nearestBoundary) <= boundaryTieEpsilon;
                currentT = nearestBoundary;
                if (crossedX) { mx += dx; x += sx; }
                if (crossedY) { my += dy; y += sy; }
                if (crossedZ) { mz += dz; z += sz; }
                var boundaryNormal = BuildInteractionRules.ResolveRayBoundaryNormal(
                    crossedX, crossedY, crossedZ, direction.X, direction.Y, direction.Z);
                normal = new Vector3D(boundaryNormal.X, boundaryNormal.Y, boundaryNormal.Z);
            }
        }
        if (Math.Abs(direction.Y) > 1e-12)
        {
            double floorT = (-0.035 - worldOrigin.Y) / direction.Y;
            if (floorT >= 0 && floorT <= reach / 16.0 && (blockHit is null || floorT < blockHit.Distance))
            {
                Point3D p = worldOrigin + direction * floorT;
                int mx = (int)Math.Floor(p.X * 16), mz = (int)Math.Floor(p.Z * 16);
                if (Math.Abs((long)mx) <= (long)MaxHorizontalBlockCoordinate * 16 && Math.Abs((long)mz) <= (long)MaxHorizontalBlockCoordinate * 16)
                {
                    var micro = new MicroCell(mx, 0, mz);
                    return new HitInfo(ToBlockCell(micro), new Vector3D(0, 1, 0), p, true, floorT, micro);
                }
            }
        }
        return blockHit;
    }

    private static MicroCell GetAdjacentMicroCell(HitInfo hit)
    {
        if (hit.SmallCell is not { } micro) return new MicroCell(hit.Cell.X * 16, hit.Cell.Y * 16, hit.Cell.Z * 16);
        if (hit.IsFloor) return micro;
        return OffsetMicroCell(micro, hit.Normal);
    }

    private static Cell GetAdjacentCell(HitInfo hit)
    {
        if (hit.IsFloor) return hit.Cell;
        var n = hit.Normal;
        if (Math.Abs(n.X) >= Math.Abs(n.Y) && Math.Abs(n.X) >= Math.Abs(n.Z))
            return hit.Cell with { X = hit.Cell.X + (n.X >= 0 ? 1 : -1) };
        if (Math.Abs(n.Y) >= Math.Abs(n.X) && Math.Abs(n.Y) >= Math.Abs(n.Z))
            return hit.Cell with { Y = hit.Cell.Y + (n.Y >= 0 ? 1 : -1) };
        return hit.Cell with { Z = hit.Cell.Z + (n.Z >= 0 ? 1 : -1) };
    }

}
