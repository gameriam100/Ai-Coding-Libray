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

}
