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
    private const int MaxEditOperationsPerDispatcherPass = 8;
    private const int StrokePreviewFramesPerSecond = 30;
    private const int EditChunkRefreshFramesPerSecond = 30;
    private long _lastStrokePreviewBuildTimestamp;
    private long _lastEditChunkRefreshTimestamp;
    private bool _strokePreviewRefreshPending;
    private long _lastSmallPlacePreviewBuildTimestamp;
    private bool _smallPlacePreviewRefreshPending;
    private const int MaximumSmallPlacePreviewCells = 512;
    private const int MaximumConnectedPreviewCells = 8192;
    private readonly HashSet<Cell> _connectedPreviewCells = new();
    private string? _connectedPreviewSourceId;
    private long _connectedPreviewRevision = -1;
    private bool _connectedPreviewTruncated;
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
        if (!(_isInteractive && placing))
            QueueActivePlacementCenters();
        UpdateActiveStrokePreview();
    }

    private Cell ApplyVerticalPlayerMovementToStrokeTarget(Cell target)
    {
        if (!_isInteractive || !_strokeActive) return target;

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
        bool fullPath = _brushMode == "Drawing" || _axisLockEnabled || !placing ||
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
                : _placeSpeed == "fast" ? 3 : 2;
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

    private void QueueActivePlacementCenters()
    {
        if (!_strokeActive || !_strokeIsPlacement || _isInteractive || _brushMode == "Drawing") return;
        foreach (Cell center in _strokeCenterCells)
        {
            if (!_strokePublishedCenters.Add(center)) continue;
            if (_placeQueueSet.Add(center)) _placeQueue.Enqueue(center);
        }
    }

    private Cell ConstrainStrokeTarget(Cell target)
    {
        bool shift = _axisLockEnabled || _brushMode == "Drawing";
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

    private void UpdateActiveStrokePreview()
    {
        if (!_strokeActive) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previewInterval = Math.Max(1, System.Diagnostics.Stopwatch.Frequency / StrokePreviewFramesPerSecond);
        if (_lastStrokePreviewBuildTimestamp != 0 &&
            now - _lastStrokePreviewBuildTimestamp < previewInterval)
        {
            _strokePreviewRefreshPending = true;
            return;
        }
        _lastStrokePreviewBuildTimestamp = now;
        _strokePreviewRefreshPending = false;
        var validCells = new HashSet<Cell>();
        var invalidCells = new HashSet<Cell>();
        var breakTargets = new HashSet<Cell>();
        foreach (Cell cell in _strokePreviewCells)
        {
            bool valid;
            if (_strokeIsPlacement)
            {
                valid = InBounds(cell) && (_brushMode == "Paint"
                    ? _voxels.TryGetValue(cell, out var existing) && existing.Id != SelectedBlock.Id
                    : CanPlaceCell(cell));
                if (valid) validCells.Add(cell); else invalidCells.Add(cell);
            }
            else
            {
                valid = IsFullBlockOccupied(cell);
                if (valid) breakTargets.Add(cell); else invalidCells.Add(cell);
            }
        }

        var vertices = BuildPreviewSurfaceVertices(
            validCells, PreviewValidColor,
            invalidCells, PreviewInvalidColor,
            null, PreviewWarningColor,
            breakTargets, PreviewBreakTargetColor,
            includeInternalCellEdges: true);
        SetPreviewGeometry(vertices);
        if (_isInteractive)
            CoordinatesLabel.Text = $"{(_strokeIsPlacement ? "PLACE" : "BREAK")} · {_strokeCenterCells.Count} CENTERS · {_strokePreviewCells.Count} BLOCKS";
    }


    private void UpdateSmallPlaceStrokePreview()
    {
        if (!_smallBlocksMode || !_rightDragging || _smallPlaceStrokeCells.Count == 0) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previewInterval = Math.Max(1, System.Diagnostics.Stopwatch.Frequency / StrokePreviewFramesPerSecond);
        if (_lastSmallPlacePreviewBuildTimestamp != 0 &&
            now - _lastSmallPlacePreviewBuildTimestamp < previewInterval)
        {
            _smallPlacePreviewRefreshPending = true;
            return;
        }

        _lastSmallPlacePreviewBuildTimestamp = now;
        _smallPlacePreviewRefreshPending = false;
        ushort selectedMaterialId = _materials.GetId(SelectedBlock);
        int firstIndex = Math.Max(0, _smallPlaceStrokeCells.Count - MaximumSmallPlacePreviewCells);
        var validCells = new HashSet<MicroCell>();
        var invalidCells = new HashSet<MicroCell>();
        var warningCells = new HashSet<MicroCell>();
        for (int i = firstIndex; i < _smallPlaceStrokeCells.Count; i++)
        {
            MicroCell target = _smallPlaceStrokeCells[i];
            if (!InMicroBounds(target)) continue;
            Cell parent = ToBlockCell(target);
            bool expandingLargeBlock = _voxels.ContainsKey(parent);
            bool alreadySelected = !expandingLargeBlock &&
                _smallVoxels.TryGetValue(target, out ushort existingMaterial) &&
                existingMaterial == selectedMaterialId;
            if (alreadySelected || IsPlayerIntersectingMicroCell(target))
                invalidCells.Add(target);
            else if (expandingLargeBlock)
                warningCells.Add(target);
            else
                validCells.Add(target);
        }

        SetPreviewGeometry(BuildSmallPreviewSurfaceVertices(
            validCells, invalidCells, warningCells, includeInternalCellEdges: true));
        int visibleCount = _smallPlaceStrokeCells.Count - firstIndex;
        CoordinatesLabel.Text = $"PLACE · {visibleCount}{(firstIndex > 0 ? "+" : "")} MICROBLOCKS";
    }

    private void UpdateConnectedGroupPreview(Cell seed)
    {
        if (!_voxels.TryGetValue(seed, out BlockDefinition? source) || source is null)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }

        if (_connectedPreviewRevision != _voxelRevision ||
            _connectedPreviewSourceId != source.Id ||
            !_connectedPreviewCells.Contains(seed))
        {
            _connectedPreviewCells.Clear();
            var queue = new Queue<Cell>();
            _connectedPreviewCells.Add(seed);
            queue.Enqueue(seed);
            _connectedPreviewTruncated = false;
            while (queue.Count > 0 && _connectedPreviewCells.Count < MaximumConnectedPreviewCells)
            {
                Cell cell = queue.Dequeue();
                Cell[] neighbors =
                [
                    new(cell.X + 1, cell.Y, cell.Z), new(cell.X - 1, cell.Y, cell.Z),
                    new(cell.X, cell.Y + 1, cell.Z), new(cell.X, cell.Y - 1, cell.Z),
                    new(cell.X, cell.Y, cell.Z + 1), new(cell.X, cell.Y, cell.Z - 1)
                ];
                foreach (Cell next in neighbors)
                {
                    if (!InBounds(next) || !_voxels.TryGetValue(next, out BlockDefinition? neighbor) ||
                        neighbor is null || neighbor.Id != source.Id || _connectedPreviewCells.Contains(next))
                        continue;
                    if (_connectedPreviewCells.Count >= MaximumConnectedPreviewCells)
                    {
                        _connectedPreviewTruncated = true;
                        break;
                    }
                    _connectedPreviewCells.Add(next);
                    queue.Enqueue(next);
                }
                if (_connectedPreviewTruncated) break;
            }
            _connectedPreviewTruncated |= queue.Count > 0;
            _connectedPreviewSourceId = source.Id;
            _connectedPreviewRevision = _voxelRevision;
        }

        string signature = $"connected-group:{source.Id}|{SelectedBlock.Id}|{_voxelRevision}";
        if (signature != _lastPreviewSignature)
        {
            _lastPreviewSignature = signature;
            SetPreviewGeometry(BuildPreviewSurfaceVertices(
                _connectedPreviewCells, PreviewValidColor,
                new HashSet<Cell>(), PreviewInvalidColor,
                includeInternalCellEdges: true));
        }
        CoordinatesLabel.Text = $"CONNECTED · {_connectedPreviewCells.Count}{(_connectedPreviewTruncated ? "+" : "")} BLOCKS · LMB BREAK · RMB REPLACE";
        ModeLabelText(_connectedPreviewCells.Count > 0);
    }

    private void CommitActiveVoxelStroke()
    {
        if (!_strokeActive)
        {
            ClearVoxelStrokeState(clearGeometry: true);
            return;
        }

        bool placing = _strokeIsPlacement;
        bool drawing = _brushMode == "Drawing";
        if (_strokePreviewTruncated && (!placing || drawing))
        {
            ShowStatus("Stroke exceeded the preview safety limit. No blocks were changed; shorten the stroke and try again.");
            ClearVoxelStrokeState(clearGeometry: true);
            return;
        }

        bool manualSingleBlock = placing && !_isInteractive && _brushMode == "Vanilla" && _brushSize == 1 && !_connectedBlocks;
        bool changed = false;
        if (placing && drawing)
        {
            var cells = _strokePreviewCells.Where(InBounds).Where(CanPlaceCell).ToList();
            if (cells.Count > 0)
            {
                CaptureStrokeUndo();
                var applied = SetVoxelsBatch(cells.Select(cell => new KeyValuePair<Cell, BlockDefinition>(cell, SelectedBlock)));
                if (applied.Count > 0)
                {
                    RefreshChunksForCells(applied, immediateBuild: true);
                    EmitEditFeedback(applied, placing: true);
                    ScheduleAutosave();
                    changed = true;
                }
            }
        }
        else if (placing && _isInteractive)
        {
            changed = _strokeCenterCells.Count > 0 &&
                ApplyPlaceCentersBatch(_strokeCenterCells, immediateBuild: true);
        }
        else
        {
            Queue<Cell> queue = placing ? _placeQueue : _breakQueue;
            HashSet<Cell> queued = placing ? _placeQueueSet : _breakQueueSet;
            if (placing)
            {
                QueueActivePlacementCenters();
            }
            else
            {
                foreach (Cell center in _strokeCenterCells)
                    if (queued.Add(center)) queue.Enqueue(center);
            }

            if (queue.Count > 0)
            {
                _lastEditTick = DateTime.UtcNow;
                _editTimer.Start();
                if (placing && (!manualSingleBlock || _strokeCenterCells.Count <= 1 || _placeSpeed is "normal" or "fast"))
                    FlushEditQueue(queue, true, immediateBuild: true);
                else if (!placing)
                    FlushEditQueue(queue, false, immediateBuild: true);
                changed = true;
            }
        }

        if (_strokePreviewTruncated && placing && !drawing)
            ShowStatus("Placement limit reached. The blocks within the limit were kept.");
        else if (!changed && _strokePreviewCells.Count > 0 && _strokePublishedCenters.Count == 0)
        {
            Cell? first = _strokeCenterCells.Count > 0 ? _strokeCenterCells[0] : null;
            if (placing && first is Cell blocked && !CanPlaceCell(blocked)) ShowStatus(GetPlacementBlockerMessage(blocked));
            else if (_strokePreviewTruncated) ShowStatus("Stroke preview reached its safety limit. Shorten the stroke and try again.");
        }

        ClearVoxelStrokeState(clearGeometry: true);
        if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
            FlushPendingEditChunkChanges(force: true);
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void ClearVoxelStrokeState(bool clearGeometry)
    {
        _strokeActive = false;
        _strokeIsPlacement = false;
        _strokeVerticalMotionRemainder = 0;
        _strokeHasVerticalPlayerMotion = false;
        _strokeFaceLockActive = false;
        _strokeStartCell = null;
        _strokeLastCenter = null;
        _strokeLineAxis = null;
        _strokeShiftLockActive = false;
        _strokeLineAnchorCell = null;
        _strokeCenterCells.Clear();
        _strokeCenterSet.Clear();
        _strokePublishedCenters.Clear();
        _strokePreviewCells.Clear();
        _strokePreviewTruncated = false;
        _strokePreviewRefreshPending = false;
        _lastStrokePreviewBuildTimestamp = 0;
        if (clearGeometry) SetPreviewGeometry(Array.Empty<float>());
    }

    private static IEnumerable<Cell> TraceVoxelLine(Cell start, Cell end)
    {
        int x = start.X, y = start.Y, z = start.Z;
        int dx = end.X - start.X, dy = end.Y - start.Y, dz = end.Z - start.Z;
        if (dx == 0 && dy == 0 && dz == 0) yield break;
        int sx = Math.Sign(dx), sy = Math.Sign(dy), sz = Math.Sign(dz);
        double txDelta = sx == 0 ? double.PositiveInfinity : 1.0 / Math.Abs(dx);
        double tyDelta = sy == 0 ? double.PositiveInfinity : 1.0 / Math.Abs(dy);
        double tzDelta = sz == 0 ? double.PositiveInfinity : 1.0 / Math.Abs(dz);
        double tx = sx == 0 ? double.PositiveInfinity : 0.5 / Math.Abs(dx);
        double ty = sy == 0 ? double.PositiveInfinity : 0.5 / Math.Abs(dy);
        double tz = sz == 0 ? double.PositiveInfinity : 0.5 / Math.Abs(dz);
        int maxSteps = Math.Abs(dx) + Math.Abs(dy) + Math.Abs(dz) + 3;
        for (int step = 0; step < maxSteps && (x != end.X || y != end.Y || z != end.Z); step++)
        {
            double next = Math.Min(tx, Math.Min(ty, tz));
            if (tx <= next + 1e-10) { x += sx; tx += txDelta; }
            if (ty <= next + 1e-10) { y += sy; ty += tyDelta; }
            if (tz <= next + 1e-10) { z += sz; tz += tzDelta; }
            yield return new Cell(x, y, z);
        }
    }

    private void EditTimer_Tick(object? sender, EventArgs e)
    {
        long started = _benchmarkRunning ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try { EditTimer_TickCore(sender, e); }
        finally
        {
            if (started > 0)
                _performancePhases.RecordEditTick((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }
    }

    private void EditTimer_TickCore(object? sender, EventArgs e)
    {
        if (_interactiveMenuOpen && !_isInteractive)
        {
            CancelActiveEditStroke();
            return;
        }
        // Sample the current aim while a button is held. This is important in
        // interactive/player mode: moving vertically changes the hit target even
        // when the mouse itself does not move.
        Point strokePoint = _isInteractive && !_interactiveMenuOpen
            ? RendererViewportCenter
            : _lastPreviewPoint;
        if (_leftDragging && _strokeActive && !_strokeIsPlacement)
            HandleBreakMovement(strokePoint);
        else if (_rightDragging)
            HandlePlaceMovement(strokePoint);

        if (_strokePreviewRefreshPending)
            UpdateActiveStrokePreview();
        if (_smallPlacePreviewRefreshPending && _rightDragging && _smallBlocksMode)
            UpdateSmallPlaceStrokePreview();
        if (_rightDragging && _strokeActive && _strokeIsPlacement && !_isInteractive)
            QueueActivePlacementCenters();

        bool queuesEmpty = _placeQueue.Count == 0 && _breakQueue.Count == 0;
        bool strokeHeld = _leftDragging || _rightDragging;
        if (queuesEmpty && !strokeHeld && !(_smallBlocksMode && _rightDragging))
        {
            FlushPendingEditChunkChanges(force: true);
            _editTimer.Stop();
            if (!_rightDragging && !_leftDragging)
            {
                _strokeUndoCaptured = false;
                _drawingAxis = null;
            }
            return;
        }

        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastEditTick).TotalSeconds, 0.001, 0.05);
        _lastEditTick = now;
        if (_placeQueue.Count > 0)
        {
            _placeAccumulator += dt;
            double cadence = _placeSpeed switch { "very-slow" => 0.42, "slow" => 0.12, "fast" => 0.008, _ => 0.016 };
            var centers = new List<Cell>(MaxEditOperationsPerDispatcherPass);
            while (_placeAccumulator >= cadence &&
                   centers.Count < MaxEditOperationsPerDispatcherPass && _placeQueue.Count > 0)
            {
                _placeAccumulator -= cadence;
                Cell cell = _placeQueue.Dequeue();
                _placeQueueSet.Remove(cell);
                centers.Add(cell);
            }
            if (centers.Count > 0)
                ApplyPlaceCentersBatch(centers, immediateBuild: false);
        }
        if (_breakQueue.Count > 0)
        {
            _breakAccumulator += dt;
            double cadence = _buildSpeed switch { "very-slow" => 0.24, "slow" => 0.12, "fast" => 0.008, _ => 0.016 };
            int processed = 0;
            while (_breakAccumulator >= cadence &&
                   processed < MaxEditOperationsPerDispatcherPass && _breakQueue.Count > 0)
            {
                _breakAccumulator -= cadence;
                var cell = _breakQueue.Dequeue();
                _breakQueueSet.Remove(cell);
                ApplyBreakAt(cell, rebuild: false);
                processed++;
            }
        }

        // Coalesce many placements into fewer chunk snapshots while preserving live
        // edits. A final drained queue always forces the latest meshes to rebuild.
        FlushPendingEditChunkChanges(
            force: _placeQueue.Count == 0 && _breakQueue.Count == 0 && !_rightDragging && !_leftDragging);
        if (_placeQueue.Count == 0 && _breakQueue.Count == 0 && !_rightDragging && !_leftDragging)
        {
            _editTimer.Stop();
            _strokeUndoCaptured = false;
            _drawingAxis = null;
        }
    }

    private void FlushEditQueue(Queue<Cell> queue, bool place, bool immediateBuild = true)
    {
        if (_interactiveMenuOpen && !_isInteractive)
        {
            queue.Clear();
            if (place) _placeQueueSet.Clear(); else _breakQueueSet.Clear();
            return;
        }
        int processed = 0;
        if (place)
        {
            var centers = new List<Cell>(MaxEditOperationsPerDispatcherPass);
            while (queue.Count > 0 && centers.Count < MaxEditOperationsPerDispatcherPass)
            {
                Cell cell = queue.Dequeue();
                _placeQueueSet.Remove(cell);
                centers.Add(cell);
            }
            if (centers.Count > 0)
                ApplyPlaceCentersBatch(centers, immediateBuild);
        }
        else
        {
            while (queue.Count > 0 && processed < MaxEditOperationsPerDispatcherPass)
            {
                Cell cell = queue.Dequeue();
                _breakQueueSet.Remove(cell);
                ApplyBreakAt(cell, rebuild: false);
                processed++;
            }
        }
        if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
        {
            FlushPendingEditChunkChanges(force: true);
            _editTimer.Stop();
        }
        else
        {
            _lastEditTick = DateTime.UtcNow;
            if (!_editTimer.IsEnabled) _editTimer.Start();
        }
    }

    private void FlushPendingEditChunkChanges(bool force = false)
    {
        if (_pendingRenderCells.Count == 0) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long refreshInterval = Math.Max(1,
            System.Diagnostics.Stopwatch.Frequency / EditChunkRefreshFramesPerSecond);
        if (!force && _lastEditChunkRefreshTimestamp != 0 &&
            now - _lastEditChunkRefreshTimestamp < refreshInterval)
            return;

        Cell[] changedCells = _pendingRenderCells.ToArray();
        _pendingRenderCells.Clear();
        RefreshChunksForCells(changedCells, immediateBuild: true);
        _lastEditChunkRefreshTimestamp = now;
    }

    private void StartDrawingPlane(HitInfo hit)
    {
        if (_drawingPlane == "Floor")
        {
            _drawingAxis = "y";
            _drawingPlaneCoordinate = hit.Cell.Y + 0.5;
        }
        else
        {
            var n = hit.Normal;
            _drawingAxis = Math.Abs(n.X) >= Math.Abs(n.Z) ? "x" : "z";
            _drawingPlaneCoordinate = (_drawingAxis == "x" ? hit.Cell.X : hit.Cell.Z) + 0.5;
        }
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
        Vector3D normal = ResolveHitFaceNormal(hit, GetRay(point)?.Direction ?? hit.Normal);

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
        double origin = _drawingAxis switch { "x" => ray.Value.Origin.X, "y" => ray.Value.Origin.Y, _ => ray.Value.Origin.Z };
        double direction = _drawingAxis switch { "x" => ray.Value.Direction.X, "y" => ray.Value.Direction.Y, _ => ray.Value.Direction.Z };
        if (Math.Abs(direction) < 1e-7) return null;
        double t = (_drawingPlaneCoordinate - origin) / direction;
        if (t <= 0 || !double.IsFinite(t)) return null;
        var hit = ray.Value.Origin + ray.Value.Direction * t;
        int x = (int)Math.Floor(hit.X);
        int y = (int)Math.Floor(hit.Y);
        int z = (int)Math.Floor(hit.Z);
        if (_drawingAxis == "x") x = (int)Math.Floor(_drawingPlaneCoordinate);
        if (_drawingAxis == "y") y = (int)Math.Floor(_drawingPlaneCoordinate);
        if (_drawingAxis == "z") z = (int)Math.Floor(_drawingPlaneCoordinate);
        var cell = new Cell(x, y, z);
        return InBounds(cell) ? cell : null;
    }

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

        bool verticalTie = Math.Abs(chunkY - chunkExit) <= tieEpsilon &&
            Math.Abs(direction.Y) > 0.08;
        if (verticalTie)
            entryNormal = new Vector3D(0, -stepY, 0);
        else if (chunkX <= chunkY && chunkX <= chunkZ)
            entryNormal = new Vector3D(-stepX, 0, 0);
        else if (chunkY <= chunkZ)
            entryNormal = new Vector3D(0, -stepY, 0);
        else
            entryNormal = new Vector3D(0, 0, -stepZ);

        currentT = chunkExit;
        return true;
    }

    private HitInfo? GetHit(Point point)
    {
        if (_smallBlocksMode) return GetSmallBlockHit(point);
        var ray = GetRay(point);
        if (ray is null) return null;

        Point3D origin = ray.Value.Origin;
        Vector3D direction = ray.Value.Direction;
        if (direction.LengthSquared < 1e-12) return null;
        direction.Normalize();

        // An empty ray must not walk thousands of blocks through the voxel store.
        // The editor can still reach the full visible world plus its camera offset.
        double reach = _infiniteRange || _twoDMode
            ? GetEditorRayTraceReachBlocks()
            : _blockRange;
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
            RenderChunkKey lastChunkKey = default;
            bool hasLastChunkKey = false;
            bool chunkHasBlocks = false;

            for (int step = 0; step < maxSteps && currentT <= exit + 1e-7 && currentT <= traceReach; step++)
            {
                var cell = new Cell(x, y, z);
                RenderChunkKey chunkKey = GetRenderChunkKey(cell);
                if (!hasLastChunkKey || chunkKey != lastChunkKey)
                {
                    lastChunkKey = chunkKey;
                    hasLastChunkKey = true;
                    chunkHasBlocks = HasPickableCellsInChunk(chunkKey, includeSmallBlocks: false);
                }

                if (!chunkHasBlocks ||
                    TrySkipUnoccupiedPickChunk(
                        _collisionOccupancy, origin, chunkKey, direction, null,
                        ref x, ref y, ref z, stepX, stepY, stepZ,
                        deltaX, deltaY, deltaZ, ref maxX, ref maxY, ref maxZ,
                        ref currentT, exit, traceReach, RenderChunkSize,
                        out Vector3D skippedNormal))
                {
                    if (TrySkipEmptyPickChunk(
                        ref x, ref y, ref z, stepX, stepY, stepZ,
                        deltaX, deltaY, deltaZ, ref maxX, ref maxY, ref maxZ,
                        ref currentT, exit, traceReach, RenderChunkSize, direction,
                        out skippedNormal))
                    {
                        normal = skippedNormal;
                        continue;
                    }
                }
                else if (_collisionOccupancy.IsOccupied(cell))
                {
                    if (normal.LengthSquared < 1e-8)
                    {
                        if (Math.Abs(direction.Y) >= Math.Abs(direction.X) && Math.Abs(direction.Y) >= Math.Abs(direction.Z)) normal = new Vector3D(0, -Math.Sign(direction.Y), 0);
                        else if (Math.Abs(direction.X) >= Math.Abs(direction.Z)) normal = new Vector3D(-Math.Sign(direction.X), 0, 0);
                        else normal = new Vector3D(0, 0, -Math.Sign(direction.Z));
                    }
                    blockHit = new HitInfo(cell, normal, origin + direction * currentT, false, currentT);
                    break;
                }

                // Advance through the nearest voxel boundary. This is a constant-time dictionary lookup per crossed cell,
                // instead of asking WPF to ray-test every rendered mesh on every mouse movement.
                double nearestBoundary = Math.Min(maxX, Math.Min(maxY, maxZ));
                bool verticalEdgeTie = Math.Abs(maxY - nearestBoundary) <= 1e-9 && Math.Abs(direction.Y) > 0.08;
                if (verticalEdgeTie)
                {
                    // Treat a near-exact edge/corner crossing as one event. Advance
                    // every tied axis together so the ray never steps backward in T
                    // and cannot select the side-adjacent cell before the upper cell.
                    currentT = nearestBoundary;
                    if (Math.Abs(maxX - nearestBoundary) <= 1e-9) { maxX += deltaX; x += stepX; }
                    if (Math.Abs(maxY - nearestBoundary) <= 1e-9) { maxY += deltaY; y += stepY; }
                    if (Math.Abs(maxZ - nearestBoundary) <= 1e-9) { maxZ += deltaZ; z += stepZ; }
                    normal = new Vector3D(0, -stepY, 0);
                }
                else if (maxX <= maxY && maxX <= maxZ)
                {
                    currentT = maxX; maxX += deltaX; x += stepX; normal = new Vector3D(-stepX, 0, 0);
                }
                else if (maxY <= maxZ)
                {
                    currentT = maxY; maxY += deltaY; y += stepY; normal = new Vector3D(0, -stepY, 0);
                }
                else
                {
                    currentT = maxZ; maxZ += deltaZ; z += stepZ; normal = new Vector3D(0, 0, -stepZ);
                }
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
        double reach = _infiniteRange || _twoDMode
            ? GetEditorRayTraceReachBlocks() * 16.0
            : _blockRange * 16.0;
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
                }

                if (!chunkHasBlocks ||
                    TrySkipUnoccupiedPickChunk(
                        _microCollisionOccupancy, origin, chunkKey, direction, _collisionOccupancy,
                        ref x, ref y, ref z, sx, sy, sz,
                        dx, dy, dz, ref mx, ref my, ref mz,
                        ref currentT, exit, traceReach, microChunkSize,
                        out Vector3D skippedNormal))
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
                else if (InMicroBounds(micro) && (_smallVoxels.ContainsKey(micro) || _collisionOccupancy.IsOccupied(blockCell)))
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
                bool verticalEdgeTie = Math.Abs(my - nearestBoundary) <= 1e-9 && Math.Abs(direction.Y) > 0.08;
                if (verticalEdgeTie)
                {
                    // Mirror the full-size voxel DDA: consume all boundaries that
                    // are effectively simultaneous, preferring the vertical face.
                    currentT = nearestBoundary;
                    if (Math.Abs(mx - nearestBoundary) <= 1e-9) { mx += dx; x += sx; }
                    if (Math.Abs(my - nearestBoundary) <= 1e-9) { my += dy; y += sy; }
                    if (Math.Abs(mz - nearestBoundary) <= 1e-9) { mz += dz; z += sz; }
                    normal = new Vector3D(0, -sy, 0);
                }
                else if (mx <= my && mx <= mz) { currentT = mx; mx += dx; x += sx; normal = new Vector3D(-sx, 0, 0); }
                else if (my <= mz) { currentT = my; my += dy; y += sy; normal = new Vector3D(0, -sy, 0); }
                else { currentT = mz; mz += dz; z += sz; normal = new Vector3D(0, 0, -sz); }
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

    private void UpdatePreview(Point point, double minimumIntervalMilliseconds = 8)
    {
        _lastPreviewPoint = point;
        var previewNow = DateTime.UtcNow;
        if ((previewNow - _lastPreviewBuild).TotalMilliseconds < minimumIntervalMilliseconds) return;
        _lastPreviewBuild = previewNow;
        if (_strokeActive)
        {
            // Pointer events can arrive faster than a full active-stroke preview
            // rebuild. Coalesce them to the normal hover-preview cadence.
            UpdateActiveStrokePreview();
            return;
        }
        if (IsSelectionToolActive())
        {
            var selectionHit = GetHit(point);
            if (_selectionModeEnabled)
                UpdateSelectionOperationPreview(selectionHit?.Cell);
            else
            {
                _lastPreviewSignature = null;
                ClearPreviewGeometry();
                CoordinatesLabel.Text = selectionHit is null ? "—" : $"X {selectionHit.Cell.X}  Y {selectionHit.Cell.Y}  Z {selectionHit.Cell.Z}";
            }
            return;
        }
        if (_activeTab == "attributes")
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            var attributeHit = GetHit(point);
            CoordinatesLabel.Text = attributeHit is null ? "—" : $"X {attributeHit.Cell.X}  Y {attributeHit.Cell.Y}  Z {attributeHit.Cell.Z}";
            return;
        }

        var hit = GetHit(point);
        if (_smallBlocksMode && _rightDragging && _smallPlaceStrokeCells.Count > 0)
        {
            UpdateSmallPlaceStrokePreview();
            return;
        }
        if (hit is null)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            CoordinatesLabel.Text = "—";
            return;
        }

        if (_smallBlocksMode)
        {
            if (hit.SmallCell is not { } hitMicro)
            {
                _lastPreviewSignature = null;
                ClearPreviewGeometry();
                CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}";
                return;
            }

            bool assisted = false;
            MicroCell microTarget = _brushMode == "Paint"
                ? hitMicro
                : ResolveAdjacentMicroCell(hit, point, out assisted);
            if (!InMicroBounds(microTarget))
            {
                _lastPreviewSignature = null;
                ClearPreviewGeometry();
                return;
            }

            Cell parent = ToBlockCell(microTarget);
            bool expandingLargeBlock = _voxels.ContainsKey(parent);
            ushort selectedMaterialId = _materials.GetId(SelectedBlock);
            bool alreadySelected = !expandingLargeBlock &&
                _smallVoxels.TryGetValue(microTarget, out ushort existingMaterial) &&
                existingMaterial == selectedMaterialId;
            bool playerBlocked = IsPlayerIntersectingMicroCell(microTarget);
            bool valid = !alreadySelected && !playerBlocked;
            string microSignature = $"micro:{microTarget.X},{microTarget.Y},{microTarget.Z}|{hitMicro.X},{hitMicro.Y},{hitMicro.Z}|{_voxelRevision}|{SelectedBlock.Id}|{_brushMode}|{_cameraEye.X:0.###},{_cameraEye.Y:0.###},{_cameraEye.Z:0.###}|{expandingLargeBlock}|{playerBlocked}|{assisted}";
            if (microSignature != _lastPreviewSignature)
            {
                _lastPreviewSignature = microSignature;
                Color previewColor = !valid
                    ? PreviewInvalidColor
                    : expandingLargeBlock || assisted ? PreviewWarningColor : PreviewValidColor;
                SetPreviewGeometry(BuildSmallPreviewSurfaceVertices(microTarget, previewColor));
                ModeLabelText(valid);
            }
            CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}  ·  1/16";
            return;
        }

        if (_connectedBlocks)
        {
            UpdateConnectedGroupPreview(hit.Cell);
            return;
        }

        Cell? target = _brushMode == "Paint" ? hit.Cell : ResolvePlaceTarget(point, hit);
        if (_brushMode == "Drawing" && _drawingAxis is not null) target = GetDrawingPlaneTarget(point);
        if (target is null)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }
        if (!InBounds(target.Value))
        {
            _lastPreviewSignature = null;
            SetPreviewGeometry(Array.Empty<float>());
            return;
        }

        bool assistedPlacement = _brushMode == "Vanilla" && _lastPlacementResolution?.Assisted == true;
        string faceSignature = $"{hit.Cell.X},{hit.Cell.Y},{hit.Cell.Z}|{hit.Normal.X:0.###},{hit.Normal.Y:0.###},{hit.Normal.Z:0.###}";
        string previewSignature = $"{target.Value.X},{target.Value.Y},{target.Value.Z}|{faceSignature}|{_brushMode}|{_brushShape}|{_brushSize}|{_drawingAxis}|{_voxelRevision}|{_isInteractive}|{true}|{assistedPlacement}";
        if (previewSignature == _lastPreviewSignature)
        {
            CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}";
            return;
        }
        _lastPreviewSignature = previewSignature;

        var validCells = new HashSet<Cell>();
        var warningCells = new HashSet<Cell>();
        var invalidCells = new HashSet<Cell>();
        foreach (var cell in GetBrushCells(target.Value).Distinct())
        {
            bool inBounds = InBounds(cell);
            bool valid = inBounds && (_brushMode == "Paint"
                ? _voxels.TryGetValue(cell, out var paintExisting) && paintExisting.Id != SelectedBlock.Id
                : CanPlaceCell(cell));
            // Empty in-bounds cells are simply not paint targets. Out-of-bounds
            // brush cells remain visible in red so edge brushes do not look valid
            // when only part of the requested shape can actually be placed.
            if (_brushMode == "Paint" && inBounds && !valid) continue;
            if (!valid) invalidCells.Add(cell);
            else if (assistedPlacement) warningCells.Add(cell);
            else validCells.Add(cell);
        }

        // Preview the resolved destination cells so the ghost matches the queued placement.
        float[] surfaceVertices = BuildPreviewSurfaceVertices(
            validCells, PreviewValidColor,
            invalidCells, PreviewInvalidColor,
            warningCells, PreviewWarningColor,
            includeInternalCellEdges: true);
        SetPreviewGeometry(surfaceVertices);

        bool previewValid = invalidCells.Count == 0 && validCells.Count + warningCells.Count > 0;
        string hintText;
        if (_brushMode == "Paint")
        {
            hintText = $"PAINT · {hit.Cell.X},{hit.Cell.Y},{hit.Cell.Z}   ·   LMB BREAK · same cell";
        }
        else if (!previewValid)
        {
            string reason = invalidCells.Count > 0
                ? (invalidCells.Count == 1 ? GetPlacementBlockerMessage(invalidCells.First()) : $"{invalidCells.Count} brush cells are blocked.")
                : "No valid placement cells.";
            hintText = $"BLOCKED · {reason} · LMB BREAK {hit.Cell.X},{hit.Cell.Y},{hit.Cell.Z}";
        }
        else if (assistedPlacement)
        {
            hintText = $"TOP-FACE ASSIST · LMB BREAK {hit.Cell.X},{hit.Cell.Y},{hit.Cell.Z} · RMB PLACE {target.Value.X},{target.Value.Y},{target.Value.Z} · Alt = exact face";
        }
        else
        {
            hintText = $"LMB BREAK {hit.Cell.X},{hit.Cell.Y},{hit.Cell.Z}   ·   RMB PLACE {target.Value.X},{target.Value.Y},{target.Value.Z}   ·   Alt = exact face";
        }

        CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}";
        ModeLabelText(previewValid);
    }


    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void SetPreviewGeometry(float[] vertices)
    {
        // Preview meshes are rebuilt only when the actual vertex geometry changes.
        // This avoids re-uploading identical overlay buffers after unrelated edits.
        if (vertices.AsSpan().SequenceEqual(_lastPreviewGeometryVertices))
            return;

        _lastPreviewGeometryVertices = vertices;
        bool hasGeometry = vertices.Length > 0;
        if (!hasGeometry && !_previewGeometryActive)
            return;

        _previewGeometryActive = hasGeometry;
        _renderBackend.SetPreviewSurfaces(vertices);
        RequestViewportRender();
    }

    private void ClearPreviewGeometry()
    {
        SetPreviewGeometry(Array.Empty<float>());
    }

    private float[] BuildSmallPreviewSurfaceVertices(MicroCell cell, Color color)
    {
        const float size = 1f / 16f;
        const float epsilon = 0.0015f;
        float x0 = cell.X * size - epsilon;
        float y0 = cell.Y * size - epsilon;
        float z0 = cell.Z * size - epsilon;
        float x1 = (cell.X + 1) * size + epsilon;
        float y1 = (cell.Y + 1) * size + epsilon;
        float z1 = (cell.Z + 1) * size + epsilon;
        Point3D[] corners =
        [
            new(x0,y0,z0), new(x1,y0,z0), new(x1,y1,z0), new(x0,y1,z0),
            new(x0,y0,z1), new(x1,y0,z1), new(x1,y1,z1), new(x0,y1,z1)
        ];
        int[] edges = [0,1,1,2,2,3,3,0,4,5,5,6,6,7,7,4,0,4,1,5,2,6,3,7];
        var vertices = new List<float>(edges.Length / 2 * 24 * 7);
        Point3D center = new((cell.X + 0.5) * size, (cell.Y + 0.5) * size, (cell.Z + 0.5) * size);
        double width = Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, size * 0.15, 2.0);
        for (int i = 0; i < edges.Length; i += 2)
            AppendThickPreviewEdge(vertices, corners[edges[i]], corners[edges[i + 1]], color, width);
        return vertices.ToArray();
    }


    private float[] BuildSmallPreviewSurfaceVertices(
        HashSet<MicroCell> validCells,
        HashSet<MicroCell> invalidCells,
        HashSet<MicroCell> warningCells,
        bool includeInternalCellEdges = false)
    {
        var allCells = new HashSet<MicroCell>(validCells);
        allCells.UnionWith(invalidCells);
        allCells.UnionWith(warningCells);
        if (allCells.Count == 0) return Array.Empty<float>();

        var edges = new Dictionary<
            (int Ax, int Ay, int Az, int Bx, int By, int Bz),
            (Point3D A, Point3D B, Color Color, int Priority)>();
        var faces = CubeFaces();
        const double size = 1.0 / 16.0;
        foreach (MicroCell cell in allCells)
        {
            Color color = invalidCells.Contains(cell)
                ? PreviewInvalidColor
                : warningCells.Contains(cell) ? PreviewWarningColor : PreviewValidColor;
            int priority = invalidCells.Contains(cell) ? 2 : warningCells.Contains(cell) ? 1 : 0;
            for (int faceIndex = 0; faceIndex < faces.Length; faceIndex++)
            {
                MicroCell neighbor = faceIndex switch
                {
                    0 => new MicroCell(cell.X, cell.Y + 1, cell.Z),
                    1 => new MicroCell(cell.X, cell.Y - 1, cell.Z),
                    2 => new MicroCell(cell.X + 1, cell.Y, cell.Z),
                    3 => new MicroCell(cell.X - 1, cell.Y, cell.Z),
                    4 => new MicroCell(cell.X, cell.Y, cell.Z + 1),
                    _ => new MicroCell(cell.X, cell.Y, cell.Z - 1)
                };
                if (!includeInternalCellEdges && allCells.Contains(neighbor)) continue;

                var face = faces[faceIndex];
                Point3D a = new((cell.X + face.A.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.A.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.A.Z + face.Normal.Z * 0.003) * size);
                Point3D b = new((cell.X + face.B.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.B.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.B.Z + face.Normal.Z * 0.003) * size);
                Point3D c = new((cell.X + face.C.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.C.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.C.Z + face.Normal.Z * 0.003) * size);
                Point3D d = new((cell.X + face.D.X + face.Normal.X * 0.003) * size,
                    (cell.Y + face.D.Y + face.Normal.Y * 0.003) * size,
                    (cell.Z + face.D.Z + face.Normal.Z * 0.003) * size);
                AddEdge(a, b, color, priority);
                AddEdge(b, c, color, priority);
                AddEdge(c, d, color, priority);
                AddEdge(d, a, color, priority);
            }
        }

        var output = new List<float>(edges.Count * 24 * 7);
        double minX = allCells.Min(cell => cell.X), maxX = allCells.Max(cell => cell.X) + 1.0;
        double minY = allCells.Min(cell => cell.Y), maxY = allCells.Max(cell => cell.Y) + 1.0;
        double minZ = allCells.Min(cell => cell.Z), maxZ = allCells.Max(cell => cell.Z) + 1.0;
        Point3D center = new((minX + maxX) * size * 0.5,
            (minY + maxY) * size * 0.5, (minZ + maxZ) * size * 0.5);
        double width = Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, size * 0.15, 2.0);
        foreach (var edge in edges.Values)
            AppendThickPreviewEdge(output, edge.A, edge.B, edge.Color, width);
        return output.ToArray();

        void AddEdge(Point3D a, Point3D b, Color color, int priority)
        {
            int ax = (int)Math.Round(a.X / size), ay = (int)Math.Round(a.Y / size), az = (int)Math.Round(a.Z / size);
            int bx = (int)Math.Round(b.X / size), by = (int)Math.Round(b.Y / size), bz = (int)Math.Round(b.Z / size);
            if (ax > bx || (ax == bx && (ay > by || (ay == by && az > bz))))
            {
                (ax, bx) = (bx, ax);
                (ay, by) = (by, ay);
                (az, bz) = (bz, az);
                (a, b) = (b, a);
            }

            var key = (ax, ay, az, bx, by, bz);
            if (!edges.TryGetValue(key, out var current) || priority > current.Priority)
                edges[key] = (a, b, color, priority);
        }
    }

    private float[] BuildPreviewSurfaceVertices(
        HashSet<Cell> validCells, Color validColor,
        HashSet<Cell> invalidCells, Color invalidColor,
        HashSet<Cell>? warningCells = null, Color? warningColor = null,
        HashSet<Cell>? breakTargetCells = null, Color? breakTargetColor = null,
        bool includeInternalCellEdges = false)
    {
        var allCells = new HashSet<Cell>(validCells);
        allCells.UnionWith(invalidCells);
        if (warningCells is not null) allCells.UnionWith(warningCells);
        if (breakTargetCells is not null) allCells.UnionWith(breakTargetCells);
        if (allCells.Count == 0) return Array.Empty<float>();

        // Emit only exposed edges, keeping the placement validity color attached
        // to each edge so valid, blocked, assisted, and break targets are distinct.
        var edges = new Dictionary<
            (int Ax, int Ay, int Az, int Bx, int By, int Bz),
            (Point3D A, Point3D B, Color Color, int Priority)>();
        var faces = CubeFaces();
        foreach (Cell cell in allCells)
        {
            Color color = validColor;
            int priority = 0;
            if (breakTargetCells?.Contains(cell) == true && breakTargetColor is Color targetColor)
            {
                color = targetColor;
                priority = 3;
            }
            else if (invalidCells.Contains(cell))
            {
                color = invalidColor;
                priority = 2;
            }
            else if (warningCells?.Contains(cell) == true && warningColor is Color assistedColor)
            {
                color = assistedColor;
                priority = 1;
            }

            for (int faceIndex = 0; faceIndex < faces.Length; faceIndex++)
            {
                Cell neighbor = faceIndex switch
                {
                    0 => cell with { Y = cell.Y + 1 },
                    1 => cell with { Y = cell.Y - 1 },
                    2 => cell with { X = cell.X + 1 },
                    3 => cell with { X = cell.X - 1 },
                    4 => cell with { Z = cell.Z + 1 },
                    _ => cell with { Z = cell.Z - 1 }
                };
                if (!includeInternalCellEdges && allCells.Contains(neighbor)) continue;

                var face = faces[faceIndex];
                Point3D a = new(cell.X + face.A.X + face.Normal.X * 0.003,
                    cell.Y + face.A.Y + face.Normal.Y * 0.003,
                    cell.Z + face.A.Z + face.Normal.Z * 0.003);
                Point3D b = new(cell.X + face.B.X + face.Normal.X * 0.003,
                    cell.Y + face.B.Y + face.Normal.Y * 0.003,
                    cell.Z + face.B.Z + face.Normal.Z * 0.003);
                Point3D c = new(cell.X + face.C.X + face.Normal.X * 0.003,
                    cell.Y + face.C.Y + face.Normal.Y * 0.003,
                    cell.Z + face.C.Z + face.Normal.Z * 0.003);
                Point3D d = new(cell.X + face.D.X + face.Normal.X * 0.003,
                    cell.Y + face.D.Y + face.Normal.Y * 0.003,
                    cell.Z + face.D.Z + face.Normal.Z * 0.003);
                AddEdge(a, b, color, priority);
                AddEdge(b, c, color, priority);
                AddEdge(c, d, color, priority);
                AddEdge(d, a, color, priority);
            }
        }

        var output = new List<float>(edges.Count * 24 * 7);
        double minX = allCells.Min(cell => cell.X), maxX = allCells.Max(cell => cell.X) + 1.0;
        double minY = allCells.Min(cell => cell.Y), maxY = allCells.Max(cell => cell.Y) + 1.0;
        double minZ = allCells.Min(cell => cell.Z), maxZ = allCells.Max(cell => cell.Z) + 1.0;
        Point3D center = new((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);
        double width = Math.Clamp(GetWorldUnitsPerScreenPixel(center) * 3.0, 0.06, 8.0);
        foreach (var edge in edges.Values)
            AppendThickPreviewEdge(output, edge.A, edge.B, edge.Color, width);
        return output.ToArray();

        void AddEdge(Point3D a, Point3D b, Color color, int priority)
        {
            int ax = (int)Math.Round(a.X), ay = (int)Math.Round(a.Y), az = (int)Math.Round(a.Z);
            int bx = (int)Math.Round(b.X), by = (int)Math.Round(b.Y), bz = (int)Math.Round(b.Z);
            if (ax > bx || (ax == bx && (ay > by || (ay == by && az > bz))))
            {
                (ax, bx) = (bx, ax);
                (ay, by) = (by, ay);
                (az, bz) = (bz, az);
                (a, b) = (b, a);
            }

            var key = (ax, ay, az, bx, by, bz);
            if (!edges.TryGetValue(key, out var current) || priority > current.Priority)
                edges[key] = (a, b, color, priority);
        }

    }

    private static void AppendThickPreviewEdge(List<float> output, Point3D start, Point3D end, Color color, double width)
    {
        Vector3D delta = end - start;
        int axis = Math.Abs(delta.X) >= Math.Abs(delta.Y) && Math.Abs(delta.X) >= Math.Abs(delta.Z)
            ? 0
            : Math.Abs(delta.Y) >= Math.Abs(delta.Z) ? 1 : 2;
        int uAxis = axis == 0 ? 1 : 0;
        int vAxis = axis == 2 ? 1 : 2;
        double half = Math.Max(0.0005, width * 0.5);
        (double U, double V)[] corners =
        [
            (-half, -half), (half, -half), (half, half), (-half, half)
        ];

        Point3D Offset(Point3D point, double u, double v)
        {
            double x = point.X, y = point.Y, z = point.Z;
            if (uAxis == 0) x += u; else if (uAxis == 1) y += u; else z += u;
            if (vAxis == 0) x += v; else if (vAxis == 1) y += v; else z += v;
            return new Point3D(x, y, z);
        }

        for (int side = 0; side < 4; side++)
        {
            var first = corners[side];
            var second = corners[(side + 1) & 3];
            Point3D a = Offset(start, first.U, first.V);
            Point3D b = Offset(end, first.U, first.V);
            Point3D c = Offset(end, second.U, second.V);
            Point3D d = Offset(start, second.U, second.V);
            AddVertex(a); AddVertex(b); AddVertex(c);
            AddVertex(a); AddVertex(c); AddVertex(d);
        }

        void AddVertex(Point3D point)
        {
            output.Add((float)point.X);
            output.Add((float)point.Y);
            output.Add((float)point.Z);
            output.Add(color.R / 255f);
            output.Add(color.G / 255f);
            output.Add(color.B / 255f);
            output.Add(color.A / 255f);
        }
    }

    private void ModeLabelText(bool valid)
    {
        // The validity state is shown through the preview color; keep the coordinate pill minimal.
    }

    private bool InBounds(Cell cell) => _isBuildingCustomBlock
        ? cell.X >= 0 && cell.X < 16 && cell.Y >= 0 && cell.Y < 16 && cell.Z >= 0 && cell.Z < 16
        : Math.Abs((long)cell.X) <= MaxHorizontalBlockCoordinate &&
          cell.Y >= 0 && cell.Y < WorldHeight &&
          Math.Abs((long)cell.Z) <= MaxHorizontalBlockCoordinate;

    private bool IsPlayerIntersectingMicroCell(MicroCell cell)
    {
        if (!_isInteractive || _noClip) return false;
        const double microSize = 1.0 / 16.0;
        double radius = PlayerWidth / 2;
        double feet = _cameraEye.Y - PlayerEyeHeight;
        double head = feet + PlayerHeight;
        double left = cell.X * microSize, bottom = cell.Y * microSize, back = cell.Z * microSize;
        return left + microSize > _cameraEye.X - radius + 0.0001 &&
               left < _cameraEye.X + radius - 0.0001 &&
               bottom + microSize > feet + 0.0001 &&
               bottom < head - 0.0001 &&
               back + microSize > _cameraEye.Z - radius + 0.0001 &&
               back < _cameraEye.Z + radius - 0.0001;
    }

    private bool IsPlayerIntersecting(Cell cell)
    {
        if (!_isInteractive || _noClip) return false;
        double radius = PlayerWidth / 2;
        double feet = _cameraEye.Y - PlayerEyeHeight;
        double head = feet + PlayerHeight;
        return cell.X + 1 > _cameraEye.X - radius + 0.0001 && cell.X < _cameraEye.X + radius - 0.0001 &&
               cell.Y + 1 > feet + 0.0001 && cell.Y < head - 0.0001 &&
               cell.Z + 1 > _cameraEye.Z - radius + 0.0001 && cell.Z < _cameraEye.Z + radius - 0.0001;
    }

    private bool IsFullBlockOccupied(Cell cell) =>
        InBounds(cell) && _collisionOccupancy.IsOccupied(cell);

    private bool CanPlaceCell(Cell cell) =>
        InBounds(cell) && !_collisionOccupancy.IsOccupied(cell) && !IsPlayerIntersecting(cell);

    private string GetPlacementBlockerMessage(Cell cell)
    {
        if (!InBounds(cell)) return $"Cannot place at {cell.X}, {cell.Y}, {cell.Z}: outside the build area.";
        if (_brushMode == "Paint") return "Paint mode only changes existing blocks. Switch Brush Mode to Vanilla to stack or add blocks.";
        if (_collisionOccupancy.IsOccupied(cell)) return $"Cannot place at {cell.X}, {cell.Y}, {cell.Z}: that cell is already occupied. Aim at the top face to stack.";
        if (IsPlayerIntersecting(cell)) return "Cannot place inside the player. Move away from the target or leave Play mode.";
        return $"Placement was blocked at {cell.X}, {cell.Y}, {cell.Z}. Check the brush and selection settings.";
    }

    private IEnumerable<Cell> GetBrushCells(Cell center)
    {
        int size = Math.Clamp(_brushSize, 1, 16);
        int start = -(size - 1) / 2;
        int end = start + size - 1;
        bool drawing = _brushMode == "Drawing";
        string axis = drawing ? (_drawingAxis ?? (_drawingPlane == "Floor" ? "y" : "z")) : "";
        for (int x = start; x <= end; x++)
        for (int y = start; y <= end; y++)
        for (int z = start; z <= end; z++)
        {
            if (drawing)
            {
                if (axis == "y" && y != 0) continue;
                if (axis == "x" && x != 0) continue;
                if (axis == "z" && z != 0) continue;
            }
            if (!IsInsideBrush(x, y, z, size, _brushShape, drawing, axis)) continue;
            int px = center.X + x, py = center.Y + y, pz = center.Z + z;
            yield return new Cell(px, py, pz);
            if (_mirrorX)
            {
                if (drawing && axis == "y") yield return new Cell(center.X - x, py, pz);
                else if (drawing && axis == "x") yield return new Cell(px, py, center.Z - z);
                else if (drawing && axis == "z") yield return new Cell(center.X - x, py, pz);
                else if (!drawing) yield return new Cell(center.X - x, py, pz);
            }
            if (_mirrorY)
            {
                if (drawing && axis == "y") yield return new Cell(px, py, center.Z - z);
                else if (drawing && axis == "x") yield return new Cell(px, center.Y - y, pz);
                else if (drawing && axis == "z") yield return new Cell(px, center.Y - y, pz);
                else if (!drawing) yield return new Cell(px, center.Y - y, pz);
            }
            if (_mirrorX && _mirrorY)
            {
                if (drawing && axis == "y") yield return new Cell(center.X - x, py, center.Z - z);
                else if (drawing && axis == "x") yield return new Cell(px, center.Y - y, center.Z - z);
                else if (drawing && axis == "z") yield return new Cell(center.X - x, center.Y - y, pz);
                else if (!drawing) yield return new Cell(center.X - x, center.Y - y, pz);
            }
        }
    }

    private static bool IsInsideBrush(int x, int y, int z, int size, string shape, bool drawing, string axis)
    {
        if (shape == "Cube" || size == 1) return true;
        double radius = Math.Max(0.5, size / 2.0);
        double nx = (x + 0.5) / radius;
        double ny = (y + 0.5) / radius;
        double nz = (z + 0.5) / radius;
        if (drawing)
        {
            if (axis == "y") return shape switch
            {
                "Sphere" => nx * nx + nz * nz <= 1.3,
                "Cylinder" => nx * nx + nz * nz <= 1.2,
                "Pyramid" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Plane" => true,
                "Cone" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Diamond" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Hollow cube" => Math.Abs(x) == (size - 1) / 2 || Math.Abs(z) == (size - 1) / 2,
                "Ring" => nx * nx + nz * nz <= 1.4 && nx * nx + nz * nz >= 0.35,
                "Dome" => nx * nx + nz * nz <= 1.3,
                _ => true
            };
            if (axis == "x") return Math.Abs(y) + Math.Abs(z) <= size / 2.0;
            if (axis == "z") return Math.Abs(x) + Math.Abs(y) <= size / 2.0;
        }
        return shape switch
        {
            "Sphere" => nx * nx + ny * ny + nz * nz <= 1.3,
            "Cylinder" => nx * nx + nz * nz <= 1.2,
            "Pyramid" => Math.Abs(x) + Math.Abs(z) <= (size - 1) / 2.0 + (size - 1 - Math.Abs(y)) / 2.0,
            "Plane" => y == 0,
            "Cone" => Math.Abs(x) + Math.Abs(z) <= Math.Max(0, (size - 1 - y) / 2.0),
            "Diamond" => Math.Abs(x) + Math.Abs(y) + Math.Abs(z) <= size / 2.0,
            "Hollow cube" => Math.Abs(x) == (size - 1) / 2 || Math.Abs(y) == (size - 1) / 2 || Math.Abs(z) == (size - 1) / 2,
            "Ring" => nx * nx + nz * nz <= 1.4 && nx * nx + nz * nz >= 0.35,
            "Dome" => nx * nx + nz * nz + ny * ny <= 1.3 && y >= 0,
            _ => true
        };
    }

    private void CaptureStrokeUndo()
    {
        if (_strokeUndoCaptured) return;
        PushUndo();
        _strokeUndoCaptured = true;
    }

    private bool ApplyPlaceCentersBatch(IReadOnlyList<Cell> centers, bool immediateBuild = true)
    {
        if (centers.Count == 0) return false;
        BlockDefinition selected = SelectedBlock;
        bool customShape = selected.CustomShapeVoxels is { Length: 4096 };
        if (selected.CustomShapeVoxels is { Length: 4096 } shapeData &&
            !shapeData.Any(static occupied => occupied))
            return false;
        if (_isBuildingCustomBlock && customShape)
        {
            ShowStatus("Custom 3D blocks cannot be placed inside the 3D Block Maker.");
            return false;
        }

        var candidates = new HashSet<Cell>();
        if (customShape)
        {
            for (int i = 0; i < centers.Count; i++)
            {
                Cell parent = centers[i];
                if (!CanPlaceCell(parent)) continue;
                if (_smallVoxels.Keys.Any(micro => ToBlockCell(micro) == parent)) continue;
                candidates.Add(parent);
            }
        }
        else
        {
            bool paint = _brushMode == "Paint";
            foreach (Cell center in centers)
            foreach (Cell cell in GetBrushCells(center))
            {
                if (!InBounds(cell)) continue;
                if (paint)
                {
                    if (_voxels.TryGetValue(cell, out BlockDefinition? existing) &&
                        existing.Id != selected.Id)
                        candidates.Add(cell);
                }
                else if (CanPlaceCell(cell))
                {
                    candidates.Add(cell);
                }
            }
        }

        if (candidates.Count == 0) return false;
        CaptureStrokeUndo();
        List<Cell> applied = SetVoxelsBatch(candidates.Select(cell =>
            new KeyValuePair<Cell, BlockDefinition>(cell, selected)));
        if (applied.Count == 0) return false;
        if (immediateBuild)
            RefreshChunksForCells(applied, immediateBuild: true);
        else
            foreach (Cell cell in applied) _pendingRenderCells.Add(cell);
        EmitEditFeedback(applied, placing: true);
        ScheduleAutosave();
        return true;
    }

    private bool ApplyPlaceAt(Cell center, bool rebuild = true, bool immediateBuild = true)
    {
        if (_isBuildingCustomBlock && SelectedBlock.CustomShapeVoxels is { Length: 4096 })
        {
            ShowStatus("Custom 3D blocks cannot be placed inside the 3D Block Maker.");
            return false;
        }
        if (SelectedBlock.CustomShapeVoxels is { Length: 4096 } shape)
            return ApplyCustomShapeAt(center, shape);

        bool paint = _brushMode == "Paint";
        var cells = GetBrushCells(center).Where(InBounds).Distinct().ToList();
        var changes = cells.Where(cell => paint
                ? _voxels.TryGetValue(cell, out var existing) && existing.Id != SelectedBlock.Id
                : CanPlaceCell(cell))
            .ToList();
        if (changes.Count == 0) return false;
        CaptureStrokeUndo();
        var applied = SetVoxelsBatch(changes.Select(cell => new KeyValuePair<Cell, BlockDefinition>(cell, SelectedBlock)));
        if (applied.Count == 0) return false;
        if (rebuild) RefreshChunksForCells(applied, immediateBuild);
        else foreach (var cell in applied) _pendingRenderCells.Add(cell);
        EmitEditFeedback(applied, true);
        ScheduleAutosave();
        return true;
    }

    private bool ApplyBreakAt(Cell center, bool rebuild = true, bool immediateBuild = true)
    {
        var cells = GetBrushCells(center).Where(InBounds).Distinct().Where(_voxels.ContainsKey).ToList();
        if (cells.Count == 0)
        {
            var microCells = _smallVoxels.Keys
                .Where(micro => ToBlockCell(micro) == center)
                .ToList();
            if (microCells.Count == 0) return false;
            CaptureStrokeUndo();
            foreach (MicroCell micro in microCells) RemoveSmallVoxel(micro);
            RefreshChunksForMicroCells(microCells, immediateBuild);
            EmitEditFeedback([center], false);
            ScheduleAutosave();
            return true;
        }
        CaptureStrokeUndo();
        var brokenBlocks = cells.ToDictionary(cell => cell, cell => _voxels[cell]);
        var changed = RemoveVoxelsBatch(cells);
        if (changed.Count == 0) return false;
        if (rebuild) RefreshChunksForCells(changed, immediateBuild);
        else foreach (var cell in changed) _pendingRenderCells.Add(cell);
        EmitEditFeedback(changed, false, brokenBlocks: brokenBlocks);
        ScheduleAutosave();
        return true;
    }

    private bool ApplyCustomShapeAt(Cell parent, bool[] shape)
    {
        if (!shape.Any(occupied => occupied) || !CanPlaceCell(parent)) return false;
        if (_smallVoxels.Keys.Any(micro => ToBlockCell(micro) == parent))
        {
            ShowStatus("That block space already contains small blocks.");
            return false;
        }
        CaptureStrokeUndo();
        var applied = SetVoxelsBatch([new KeyValuePair<Cell, BlockDefinition>(parent, SelectedBlock)]);
        if (applied.Count == 0) return false;
        RefreshChunksForCells(applied, true);
        EmitEditFeedback(applied, true);
        ScheduleAutosave();
        return true;
    }

    private List<MicroCell> ExpandBlockToMicroCells(Cell parent)
    {
        if (!_voxels.TryGetValue(parent, out var block)) return new List<MicroCell>();
        RemoveVoxel(parent);
        var expanded = new List<MicroCell>(4096);
        int ox = parent.X * 16, oy = parent.Y * 16, oz = parent.Z * 16;
        for (int x = 0; x < 16; x++)
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
        {
            var micro = new MicroCell(ox + x, oy + y, oz + z);
            if (SetSmallVoxel(micro, block)) expanded.Add(micro);
        }
        return expanded;
    }

    private bool ApplySmallPlaceAt(MicroCell target)
    {
        if (!InMicroBounds(target)) return false;
        var parent = ToBlockCell(target);
        bool expandingLargeBlock = _voxels.ContainsKey(parent);
        bool alreadySelected = _smallVoxels.TryGetValue(target, out ushort existing) &&
            existing == _materials.GetId(SelectedBlock);
        if (!expandingLargeBlock && alreadySelected) return false;
        if (IsPlayerIntersectingMicroCell(target))
        {
            ShowStatus("Cannot place a small block inside the player.");
            return false;
        }

        // Snapshot before converting a full-size voxel into 4,096 microvoxels so
        // a single undo restores the exact original large block.
        CaptureStrokeUndo();
        var touched = new List<MicroCell>();
        if (expandingLargeBlock) touched.AddRange(ExpandBlockToMicroCells(parent));
        bool placed = SetSmallVoxel(target, SelectedBlock);
        if (placed) touched.Add(target);
        if (touched.Count == 0) return false;
        RefreshChunksForMicroCells(touched);
        if (placed) EmitEditFeedback([parent], true);
        ScheduleAutosave();
        return true;
    }

    private bool ApplySmallBreakAt(MicroCell target)
    {
        if (!InMicroBounds(target)) return false;
        var parent = ToBlockCell(target);
        bool expandingLargeBlock = _voxels.ContainsKey(parent);
        if (!expandingLargeBlock && !_smallVoxels.ContainsKey(target)) return false;

        // Capture before expansion; otherwise undo would preserve the converted
        // microgrid instead of restoring the single large block.
        CaptureStrokeUndo();
        var expanded = expandingLargeBlock ? ExpandBlockToMicroCells(parent) : new List<MicroCell>();
        if (!_smallVoxels.TryGetValue(target, out ushort brokenMaterialId))
        {
            if (expanded.Count > 0) RefreshChunksForMicroCells(expanded);
            return expanded.Count > 0;
        }
        BlockDefinition brokenBlock = _materials.GetBlock(brokenMaterialId);
        RemoveSmallVoxel(target);
        expanded.Add(target);
        RefreshChunksForMicroCells(expanded);
        EmitEditFeedback([parent], false, brokenBlock: brokenBlock);
        ScheduleAutosave();
        return true;
    }

    private void ApplyConnectedGroup(Cell seed, bool breaking)
    {
        if (!_voxels.TryGetValue(seed, out var source)) return;
        var queue = new Queue<Cell>();
        var visited = new HashSet<Cell> { seed };
        var result = new List<Cell>();
        queue.Enqueue(seed);
        while (queue.Count > 0 && result.Count < 250000)
        {
            var cell = queue.Dequeue();
            result.Add(cell);
            Cell[] neighbors =
            [
                new(cell.X + 1, cell.Y, cell.Z), new(cell.X - 1, cell.Y, cell.Z),
                new(cell.X, cell.Y + 1, cell.Z), new(cell.X, cell.Y - 1, cell.Z),
                new(cell.X, cell.Y, cell.Z + 1), new(cell.X, cell.Y, cell.Z - 1)
            ];
            foreach (var next in neighbors)
                if (InBounds(next) && !visited.Contains(next) && _voxels.TryGetValue(next, out var neighbor) && neighbor.Id == source.Id)
                { visited.Add(next); queue.Enqueue(next); }
        }
        PushUndo();
        var changedCells = breaking
            ? RemoveVoxelsBatch(result)
            : SetVoxelsBatch(result
                .Where(cell => !IsPlayerIntersecting(cell))
                .Select(cell => new KeyValuePair<Cell, BlockDefinition>(cell, SelectedBlock)));
        if (changedCells.Count > 0)
        {
            RefreshChunksForCells(changedCells);
            EmitEditFeedback(changedCells, !breaking, brokenBlock: breaking ? source : null);
            ScheduleAutosave();
        }
        ShowStatus(breaking ? $"Broke {changedCells.Count:N0} connected blocks." : $"Replaced {changedCells.Count:N0} connected blocks.");
    }

    private void BreakCells(IEnumerable<Cell> cells)
    {
        var targets = cells.Distinct().Where(_voxels.ContainsKey).ToList();
        if (targets.Count == 0) return;
        if (!_strokeUndoCaptured) PushUndo();
        var brokenBlocks = targets.ToDictionary(cell => cell, cell => _voxels[cell]);
        var changed = RemoveVoxelsBatch(targets);
        if (changed.Count == 0) return;
        RefreshChunksForCells(changed);
        EmitEditFeedback(changed, false, brokenBlocks: brokenBlocks);
        ScheduleAutosave();
    }

    private void PickBlockAt(Point point)
    {
        var hit = GetHit(point);
        if (hit?.SmallCell is { } micro && _smallVoxels.TryGetValue(micro, out ushort smallMaterialId))
        {
            SelectBlock(_materials.GetBlock(smallMaterialId).Id);
            return;
        }
        if (hit is not null && _voxels.TryGetValue(hit.Cell, out var block)) SelectBlock(block.Id);
    }

}
