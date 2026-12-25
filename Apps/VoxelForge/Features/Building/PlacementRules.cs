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
    // Lowest layer for a wall drawn on top of a surface.
    private int _drawingMinY = int.MinValue;

    private void StartDrawingPlane(HitInfo hit, Point point)
    {
        Vector3D rayDirection = GetRay(point)?.Direction ?? hit.Normal;
        Vector3D faceNormal = ResolveHitFaceNormal(hit, rayDirection);
        _drawingMinY = int.MinValue;
        bool sideFace = !hit.IsFloor && DominantAxis(faceNormal) != 1;
        // The ground guide cell is already the empty cell to fill; a block is not.
        int surfaceY = hit.IsFloor ? hit.Cell.Y : hit.Cell.Y + (faceNormal.Y < 0 ? -1 : 1);

        if (!sideFace && _drawingPlane == "Floor")
        {
            _drawingAxis = "y";
            _drawingPlaneCoordinate = !hit.IsFloor && faceNormal.Y < 0
                ? Math.BitDecrement((double)hit.Cell.Y)
                : surfaceY;
            return;
        }

        if (!sideFace && _drawingPlane == "Wall" && (hit.IsFloor || faceNormal.Y > 0))
        {
            // Stand the wall on the surface, through the clicked point.
            bool useX = Math.Abs(rayDirection.X) >= Math.Abs(rayDirection.Z);
            _drawingAxis = useX ? "x" : "z";
            _drawingPlaneCoordinate = useX ? hit.Point.X : hit.Point.Z;
            _drawingMinY = surfaceY;
            return;
        }

        // Side faces always draw against that face, whichever plane is selected.
        if (!BuildInteractionRules.TryResolveDrawingPlane(
            "Wall",
            hit.Cell.X, hit.Cell.Y, hit.Cell.Z,
            faceNormal.X, faceNormal.Y, faceNormal.Z,
            rayDirection.X, rayDirection.Z,
            out string axis, out double planeCoordinate))
        {
            _drawingAxis = null;
            return;
        }

        _drawingAxis = axis;
        _drawingPlaneCoordinate = planeCoordinate;
    }

    private Cell? ResolvePlaceTarget(Point point, HitInfo? hit)
    {
        _lastPlacementResolution = null;
        if (_brushMode == "Drawing" && _drawingAxis is not null)
            return GetDrawingPlaneTarget(point);
        if (_strokeActive && _strokeIsPlacement && _strokeFaceLockActive)
        {
            Cell? lockedTarget = ResolveFaceLockedStrokeTarget(point);
            if (lockedTarget is Cell locked)
            {
                _lastPlacementResolution = new SmartPlacementResolver.Result(
                    locked.X, locked.Y, locked.Z, _strokeFaceNormal,
                    Snapped: true, Assisted: false);
                return locked;
            }
        }
        if (hit is null) return null;
        if (_brushMode == "Paint") return hit.Cell;

        var resolution = ResolveSmartPlacement(hit, point, gridSize: 1.0);
        Cell target = new(resolution.X, resolution.Y, resolution.Z);
        if (hit.IsFloor && _isInteractive && IsPlayerIntersecting(target))
        {
            Vector3D forward = GetRay(point)?.Direction ??
                new Vector3D(-Math.Sin(_yaw), 0, -Math.Cos(_yaw));
            forward = new Vector3D(forward.X, 0, forward.Z);
            if (forward.LengthSquared < 1e-8)
                forward = new Vector3D(-Math.Sin(_yaw), 0, -Math.Cos(_yaw));
            forward.Normalize();
            for (int distance = 1; distance <= 4; distance++)
            {
                Cell candidate = new(
                    target.X + (int)Math.Round(forward.X * distance, MidpointRounding.AwayFromZero),
                    target.Y,
                    target.Z + (int)Math.Round(forward.Z * distance, MidpointRounding.AwayFromZero));
                if (!CanPlaceCell(candidate)) continue;
                target = candidate;
                break;
            }
        }
        _lastPlacementResolution = resolution with { X = target.X, Y = target.Y, Z = target.Z };
        return target;
    }

    private double ComputeCameraVerticalBuildIntent(Vector3D rayDirection)
    {
        if (rayDirection.LengthSquared < 1e-10) return 0;
        rayDirection.Normalize();
        double cameraDownness = Math.Clamp(-rayDirection.Y, 0.0, 1.0);
        double motionVertical = 0.0;
        double motionHorizontal = 0.0;
        long motionStamp = Interlocked.Read(ref _lastPointerMotionTimestamp);
        if (motionStamp > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(motionStamp).TotalMilliseconds <= 180)
        {
            double dx = _lastPointerDeltaX;
            double dy = _lastPointerDeltaY;
            double magnitude = Math.Sqrt(dx * dx + dy * dy);
            if (magnitude > 0.5)
            {
                Vector3D look = rayDirection;
                Vector3D worldUp = new(0, 1, 0);
                Vector3D right = Vector3D.CrossProduct(look, worldUp);
                if (right.LengthSquared < 1e-8) right = new Vector3D(Math.Cos(_yaw), 0, -Math.Sin(_yaw));
                right.Normalize();
                Vector3D viewUp = Vector3D.CrossProduct(right, look);
                viewUp.Normalize();
                Vector3D cursorMotion = right * dx - viewUp * dy;
                motionVertical = Math.Clamp(cursorMotion.Y / magnitude, -1.0, 1.0);
                motionHorizontal = Math.Clamp(Math.Abs(dx) / magnitude, 0.0, 1.0);
            }
        }
        return Math.Clamp(cameraDownness * 0.72 + motionVertical * 0.40 - motionHorizontal * 0.12, 0.0, 1.0);
    }

    private static Vector3D ResolveHitFaceNormal(HitInfo hit, Vector3D rayDirection)
    {
        if (hit.IsFloor) return new Vector3D(0, 1, 0);

        MicroCell? microCell = hit.SmallCell;
        double scale = microCell.HasValue ? 16.0 : 1.0;
        double cellX = microCell?.X ?? hit.Cell.X;
        double cellY = microCell?.Y ?? hit.Cell.Y;
        double cellZ = microCell?.Z ?? hit.Cell.Z;
        double pointX = hit.Point.X * scale;
        double pointY = hit.Point.Y * scale;
        double pointZ = hit.Point.Z * scale;

        double minX = Math.Abs(pointX - cellX);
        double maxX = Math.Abs(pointX - (cellX + 1.0));
        double minY = Math.Abs(pointY - cellY);
        double maxY = Math.Abs(pointY - (cellY + 1.0));
        double minZ = Math.Abs(pointZ - cellZ);
        double maxZ = Math.Abs(pointZ - (cellZ + 1.0));
        double faceX = Math.Min(minX, maxX);
        double faceY = Math.Min(minY, maxY);
        double faceZ = Math.Min(minZ, maxZ);
        double nearest = Math.Min(faceX, Math.Min(faceY, faceZ));

        Vector3D fallback = hit.Normal;
        if (fallback.LengthSquared < 1e-10)
            fallback = rayDirection.LengthSquared > 1e-10 ? -rayDirection : new Vector3D(0, 1, 0);
        fallback.Normalize();
        if (nearest > 0.05) return fallback;
        if (rayDirection.LengthSquared < 1e-10) rayDirection = -fallback;

        const double edgeTolerance = 0.001;
        bool xCandidate = faceX <= nearest + edgeTolerance;
        bool yCandidate = faceY <= nearest + edgeTolerance;
        bool zCandidate = faceZ <= nearest + edgeTolerance;
        double dx = Math.Abs(rayDirection.X);
        double dy = Math.Abs(rayDirection.Y);
        double dz = Math.Abs(rayDirection.Z);

        int axis = xCandidate && (!yCandidate || dx >= dy) && (!zCandidate || dx >= dz)
            ? 0
            : yCandidate && (!zCandidate || dy >= dz) ? 1 : 2;

        return axis switch
        {
            0 => new Vector3D(minX <= maxX ? -1 : 1, 0, 0),
            1 => new Vector3D(0, minY <= maxY ? -1 : 1, 0),
            _ => new Vector3D(0, 0, minZ <= maxZ ? -1 : 1)
        };
    }

    private SmartPlacementResolver.Result ResolveSmartPlacement(HitInfo hit, Point point, double gridSize)
    {
        // Match Minecraft placement: the target is exactly one cell beyond the
        // face under the cursor. A top-face hit therefore places directly above.
        Vector3D rayDirection = GetRay(point)?.Direction ?? hit.Normal;
        // Resolve edge/corner ties from the actual hit point. The initial DDA
        // normal can be biased toward Y and make side placements preview above.
        Vector3D normal = ResolveHitFaceNormal(hit, rayDirection);

        Cell target = hit.Cell;
        if (!hit.IsFloor)
        {
            int axis = DominantAxis(normal);
            int sign = VectorAxisValue(normal, axis) < 0 ? -1 : 1;
            target = OffsetCell(target, axis, sign);
        }

        return new SmartPlacementResolver.Result(
            target.X, target.Y, target.Z, normal, Snapped: true, Assisted: false);
    }

    private MicroCell ResolveAdjacentMicroCell(HitInfo hit, Point point, out bool assisted)
    {
        if (hit.SmallCell is not { } micro)
        {
            assisted = false;
            return GetAdjacentMicroCell(hit);
        }
        if (hit.IsFloor)
        {
            assisted = false;
            return micro;
        }

        var ray = GetRay(point);
        Vector3D rayDirection = ray?.Direction ?? new Vector3D(0, 0, -1);
        bool exactFaceOverride = Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);
        var scaledHitPoint = new Point3D(hit.Point.X * 16.0, hit.Point.Y * 16.0, hit.Point.Z * 16.0);
        Vector3D faceNormal = ResolveHitFaceNormal(hit, rayDirection);
        var resolution = SmartPlacementResolver.Resolve(
            micro.X, micro.Y, micro.Z,
            scaledHitPoint, faceNormal, rayDirection,
            gridSize: 1.0, snapRadius: 0.22,
            enabled: false,
            overrideAssist: exactFaceOverride,
            isFloor: false,
            verticalBuildingAssist: false,
            verticalIntentScore: ComputeCameraVerticalBuildIntent(rayDirection));
        assisted = resolution.Assisted;
        return new MicroCell(resolution.X, resolution.Y, resolution.Z);
    }

    private Cell? ResolveBreakTarget(Point point, HitInfo? hit)
    {
        if (_brushMode == "Drawing" && _drawingAxis is not null)
            return GetDrawingPlaneTarget(point);
        if (_strokeActive && !_strokeIsPlacement && _strokeFaceLockActive)
            return ResolveFaceLockedStrokeTarget(point);
        if (hit is null) return null;
        return hit.Cell;
    }

    private Cell? GetDrawingPlaneTarget(Point point)
    {
        var ray = GetRay(point);
        if (ray is null || _drawingAxis is null) return null;
        if (!BuildInteractionRules.TryResolveDrawingCell(
            ray.Value.Origin.X, ray.Value.Origin.Y, ray.Value.Origin.Z,
            ray.Value.Direction.X, ray.Value.Direction.Y, ray.Value.Direction.Z,
            _drawingAxis, _drawingPlaneCoordinate,
            out var resolved))
            return null;

        var cell = new Cell(resolved.X, Math.Max(resolved.Y, _drawingMinY), resolved.Z);
        return InBounds(cell) ? cell : null;
    }

}
