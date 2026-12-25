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
    private const int StrokePreviewFramesPerSecond = 30;
    private const int EditChunkRefreshFramesPerSecond = 30;
    private long _lastStrokePreviewBuildTimestamp;
    private long _lastEditChunkRefreshTimestamp;
    private bool _strokePreviewRefreshPending;
    private long _lastSmallPlacePreviewBuildTimestamp;
    private bool _smallPlacePreviewRefreshPending;
    private const int MaximumSmallPlacePreviewCells = 512;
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
    private readonly HashSet<Cell> _strokePublishedCenters = new();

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
        _strokeFacePlane = hit.IsFloor
            ? hitAxis
            : (_strokeFaceSign > 0 ? hitAxisCell + 1.0 : hitAxisCell);
        _strokeLineAxis = null;
        _strokePreviewTruncated = false;
        _strokeCenterCells.Clear();
        _strokeCenterSet.Clear();
        _strokePreviewCells.Clear();
        AddStrokeCenter(startCell);
        UpdateActiveStrokePreview();
    }

    private Cell ApplyVerticalPlayerMovementToStrokeTarget(Cell target)
    {
        if (!_isInteractive || !_strokeActive) return target;
        // A flat drawing layer stays put while the player flies up or down.
        if (_brushMode == "Drawing" && _drawingAxis == "y") return target;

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
        UpdateActiveStrokePreview();
    }

    private void AddStrokeCenter(Cell center)
    {
        if (!_strokeCenterSet.Add(center)) return;
        _strokeCenterCells.Add(center);
        foreach (Cell cell in GetBrushCells(center))
        {
            if (_strokePreviewCells.Count >= MaximumStrokePreviewCells)
            {
                _strokePreviewTruncated = true;
                break;
            }
            _strokePreviewCells.Add(cell);
        }
    }

    private void PlaceNewStrokeCenters()
    {
        if (!_strokeActive || !_strokeIsPlacement || _brushMode == "Drawing") return;
        var fresh = new List<Cell>();
        foreach (Cell center in _strokeCenterCells)
            if (_strokePublishedCenters.Add(center)) fresh.Add(center);
        ApplyPlaceCentersBatch(fresh);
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
        var ray = GetRay(point);
        if (ray is null) return null;
        double origin = PointAxisValue(ray.Value.Origin, _strokeFaceAxis);
        double direction = VectorAxisValue(ray.Value.Direction, _strokeFaceAxis);
        if (Math.Abs(direction) < 1e-8) return null;
        bool paintTarget = _strokeIsPlacement && _brushMode == "Paint";
        double plane = _strokeIsPlacement && !paintTarget
            ? _strokeFacePlane
            : AxisCell(start, _strokeFaceAxis) + 0.5;
        double t = (plane - origin) / direction;
        if (t <= 0 || !double.IsFinite(t)) return null;
        Point3D projected = ray.Value.Origin + ray.Value.Direction * t;
        int x = (int)Math.Floor(projected.X);
        int y = (int)Math.Floor(projected.Y);
        int z = (int)Math.Floor(projected.Z);
        int normalCell = _strokeIsPlacement && !paintTarget ? _strokePlacementAxisCell : _strokeBreakAxisCell;
        if (_strokeFaceAxis == 0) x = normalCell;
        else if (_strokeFaceAxis == 1) y = normalCell;
        else z = normalCell;
        var cell = new Cell(x, y, z);
        return InBounds(cell) ? cell : null;
    }

}
