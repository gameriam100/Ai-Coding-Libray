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
    private const int MaxEditOperationsPerDispatcherPass = 512;
    private const int EditChunkRefreshFramesPerSecond = 30;
    private long _lastEditChunkRefreshTimestamp;
    private HashSet<Cell> _connectedPreviewCells = new();
    private string? _connectedPreviewSourceId;
    private long _connectedPreviewRevision = -1;
    private CancellationTokenSource? _connectedPreviewCancellation;
    private Cell? _connectedPreviewPendingSeed;
    private long _connectedPreviewPendingRevision = -1;
    private string? _connectedPreviewPendingSourceId;
    private long _connectedPreviewGeneration;
    private int _connectedPreviewMinX, _connectedPreviewMinY, _connectedPreviewMinZ;
    private int _connectedPreviewMaxX, _connectedPreviewMaxY, _connectedPreviewMaxZ;

    private void BeginVoxelStroke(bool placing, HitInfo hit, Cell startCell, Point pointer)
    {
        ClearVoxelStrokeState(clearGeometry: false);
        _strokeActive = true;
        _strokeIsPlacement = placing;
        _strokeStartCell = startCell;
        _strokeLastCenter = startCell;
        _strokeLastCameraEye = _cameraEye;
        _strokeVerticalMotionRemainder = 0;
        _strokeHasVerticalPlayerMotion = false;
        _lastPreviewPoint = pointer;
        _strokeFaceLockActive = _brushMode != "Drawing";
        _strokeFaceNormal = placing && _lastPlacementResolution is SmartPlacementResolver.Result initialResolution
            ? initialResolution.FaceNormal
            : hit.Normal;
        if (_strokeFaceNormal.LengthSquared < 1e-10) _strokeFaceNormal = new Vector3D(0, 1, 0);
        _strokeFaceNormal.Normalize();
        _strokeFaceAxis = DominantAxis(_strokeFaceNormal);
        double normalComponent = VectorAxisValue(_strokeFaceNormal, _strokeFaceAxis);
        _strokeFaceSign = normalComponent < 0 ? -1 : 1;
        _strokeBreakAxisCell = AxisCell(hit.Cell, _strokeFaceAxis);
        _strokePlacementAxisCell = hit.IsFloor
            ? AxisCell(hit.Cell, _strokeFaceAxis)
            : _strokeBreakAxisCell + _strokeFaceSign;
        double hitAxis = PointAxisValue(hit.Point, _strokeFaceAxis);
        int hitAxisCell = AxisCell(hit.Cell, _strokeFaceAxis);
        // Placing follows the face of the block; breaking and painting the surface that was hit.
        _strokeFacePlane = hit.IsFloor || !placing || _brushMode == "Paint"
            ? hitAxis
            : (_strokeFaceSign > 0 ? hitAxisCell + 1.0 : hitAxisCell);
        _strokeLineAxis = null;
        _strokePreviewTruncated = false;
        _strokeCenterCells.Clear();
        _strokeCenterSet.Clear();
        _strokePreviewCells.Clear();
        AddStrokeCenter(startCell);
        InvalidatePreview();
    }

    private Cell ApplyVerticalPlayerMovementToStrokeTarget(Cell target)
    {
        if (!_isInteractive || !_strokeActive) return target;
        // Only a stroke on a floor or ceiling follows the flight: on a wall the aim
        // already does, and a flat drawing layer stays put.
        if (_brushMode == "Drawing" || _strokeFaceAxis != 1) return target;

        double verticalDelta = _cameraEye.Y - _strokeLastCameraEye.Y;
        _strokeLastCameraEye = _cameraEye;
        if (double.IsFinite(verticalDelta) && Math.Abs(verticalDelta) > 0.002)
        {
            _strokeHasVerticalPlayerMotion = true;
            _strokeVerticalMotionRemainder += verticalDelta;
        }

        if (!_strokeHasVerticalPlayerMotion || _strokeLastCenter is not Cell previous)
            return target;

        // Keep the stroke on its current height while the player is between
        // block boundaries. Once accumulated player movement crosses a whole
        // block, advance exactly that many cells vertically. This prevents the
        // camera ray's changing side-face intersection from turning a vertical
        // flight stroke into a sideways staircase.
        int verticalSteps = (int)Math.Truncate(_strokeVerticalMotionRemainder);
        if (verticalSteps != 0)
        {
            _strokeVerticalMotionRemainder -= verticalSteps;
            return new Cell(previous.X, previous.Y + verticalSteps, previous.Z);
        }

        return previous;
    }

    private void AddStrokeSegment(Cell target, bool placing)
    {
        if (!_strokeActive || _strokeLastCenter is not Cell previous || previous == target) return;
        if (_strokePreviewTruncated)
        {
            _strokeLastCenter = target;
            return;
        }
        IEnumerable<Cell> path;
        bool fullPath = _brushMode == "Drawing" || AxisLockActive || !placing ||
            _strokeHasVerticalPlayerMotion || (_isInteractive && placing);
        if (fullPath)
        {
            path = TraceVoxelLine(previous, target);
        }
        else
        {
            int span = Math.Max(Math.Abs(target.X - previous.X),
                Math.Max(Math.Abs(target.Y - previous.Y), Math.Abs(target.Z - previous.Z)));
            int bridgeLimit = _brushMode == "Paint" || _brushSize > 1 || _connectedBlocks
                ? 1
                : 3;
            path = span <= bridgeLimit ? TraceVoxelLine(previous, target) : new[] { target };
        }

        foreach (Cell center in path)
        {
            if (_strokeCenterCells.Count >= MaximumStrokePreviewCells)
            {
                _strokePreviewTruncated = true;
                break;
            }
            AddStrokeCenter(center);
        }
        _strokeLastCenter = target;
        InvalidatePreview();
    }

    private void AddStrokeCenter(Cell center)
    {
        if (!_strokeCenterSet.Add(center)) return;
        _strokeCenterCells.Add(center);
        EditKind kind = _strokeIsPlacement ? PlaceKind : EditKind.Break;
        foreach (Cell cell in EditRules.Candidates(center, kind, MaterialOf(PlacementBlock), CurrentBrush()))
        {
            if (_strokePreviewCells.Count >= MaximumStrokePreviewCells)
            {
                _strokePreviewTruncated = true;
                break;
            }
            _strokePreviewCells.Add(cell);
        }
    }

    // GetAsyncKeyState also sees Shift when the native render window has focus.
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short ReadStrokeKey(int virtualKey);

    private bool AxisLockActive => _axisLockEnabled;

    private Cell ConstrainStrokeTarget(Cell target)
    {
        bool shift = AxisLockActive;
        if (!shift || _strokeStartCell is not Cell start)
        {
            _strokeShiftLockActive = false;
            _strokeLineAxis = null;
            _strokeLineAnchorCell = null;
            return target;
        }

        if (!_strokeShiftLockActive)
        {
            _strokeShiftLockActive = true;
            _strokeLineAxis = null;
            _strokeLineAnchorCell = _strokeLastCenter ?? start;
        }

        Cell anchor = _strokeLineAnchorCell ?? start;
        int planeAxis = _brushMode == "Drawing" && _drawingAxis is not null
            ? _drawingAxis switch { "x" => 0, "y" => 1, _ => 2 }
            : _strokeFaceAxis;
        int axisA = planeAxis == 0 ? 1 : 0;
        int axisB = planeAxis == 2 ? 1 : 2;
        if (planeAxis == 1) { axisA = 0; axisB = 2; }

        int deltaA = AxisCell(target, axisA) - AxisCell(anchor, axisA);
        int deltaB = AxisCell(target, axisB) - AxisCell(anchor, axisB);
        if (_strokeLineAxis is null && Math.Abs(deltaA) + Math.Abs(deltaB) > 0)
            _strokeLineAxis = Math.Abs(deltaA) >= Math.Abs(deltaB) ? axisA : axisB;

        int lineAxis = _strokeLineAxis ?? axisA;
        int heldAxis = lineAxis == axisA ? axisB : axisA;
        target = SetAxisCell(target, planeAxis, AxisCell(anchor, planeAxis));
        target = SetAxisCell(target, heldAxis, AxisCell(anchor, heldAxis));
        return target;
    }

    private static int DominantAxis(Vector3D normal)
    {
        double x = Math.Abs(normal.X), y = Math.Abs(normal.Y), z = Math.Abs(normal.Z);
        return y >= x && y >= z ? 1 : x >= z ? 0 : 2;
    }

    private static int AxisCell(Cell value, int axis) => axis switch { 0 => value.X, 1 => value.Y, _ => value.Z };

    private static Cell SetAxisCell(Cell value, int axis, int coordinate) => axis switch
    {
        0 => value with { X = coordinate },
        1 => value with { Y = coordinate },
        _ => value with { Z = coordinate }
    };

    private Cell? ResolveFaceLockedStrokeTarget(Point point)
    {
        if (!_strokeActive || !_strokeFaceLockActive || _strokeStartCell is not Cell start) return null;
        if (GetRay(point) is not { } ray ||
            !EditRules.TryProjectOnPlane(ray.Origin.X, ray.Origin.Y, ray.Origin.Z,
                ray.Direction.X, ray.Direction.Y, ray.Direction.Z, _strokeFaceAxis, _strokeFacePlane,
                _strokeIsPlacement && _brushMode != "Paint" ? _strokePlacementAxisCell : _strokeBreakAxisCell,
                CurrentReach(), out Cell cell))
            return null;
        if (_strokeLastCenter is Cell last && last != cell && OnSeamOf(last, ray)) return last;
        return InBounds(cell) ? cell : null;
    }

    /// <summary>The ray is still within the seam margin of this cell on the locked plane.</summary>
    private bool OnSeamOf(Cell cell, Ray3D ray)
    {
        Vector3D direction = ray.Direction;
        direction.Normalize();
        Span<int> low = [cell.X, cell.Y, cell.Z];
        double along = _strokeFaceAxis == 0 ? direction.X : _strokeFaceAxis == 1 ? direction.Y : direction.Z;
        return AimRules.KeepsFace(ray.Origin.X, ray.Origin.Y, ray.Origin.Z, direction.X, direction.Y, direction.Z,
            _strokeFaceAxis, along > 0 ? -1 : 1, _strokeFacePlane,
            low[(_strokeFaceAxis + 1) % 3], low[(_strokeFaceAxis + 2) % 3], 1.0,
            double.PositiveInfinity, CurrentReach(), out _);
    }

}
