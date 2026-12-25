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
    private void BeginSelectionHandleDrag(SelectionHandleHit hit, Point point)
    {
        if (_selectionA is null || _selectionB is null) return;
        var a = _selectionA.Value;
        var b = _selectionB.Value;
        Point3D center = new((Math.Min(a.X, b.X) + Math.Max(a.X, b.X) + 1) / 2.0,
            (Math.Min(a.Y, b.Y) + Math.Max(a.Y, b.Y) + 1) / 2.0,
            (Math.Min(a.Z, b.Z) + Math.Max(a.Z, b.Z) + 1) / 2.0);
        Point? centerScreen = ProjectWorldPoint(center);
        Point? xScreen = ProjectWorldPoint(center + new Vector3D(1, 0, 0));
        Point? zScreen = ProjectWorldPoint(center + new Vector3D(0, 0, 1));
        Vector sx = centerScreen is not null && xScreen is not null ? xScreen.Value - centerScreen.Value : new Vector(48, 0);
        Vector sz = centerScreen is not null && zScreen is not null ? zScreen.Value - centerScreen.Value : new Vector(0, 48);
        if (sx.LengthSquared < 0.1) sx = new Vector(48, 0);
        if (sz.LengthSquared < 0.1) sz = new Vector(0, 48);
        double determinant = sx.X * sz.Y - sz.X * sx.Y;
        // Looking near level squashes the ground plane; steer by camera heading instead.
        if (sx.Length < 16 || sz.Length < 16 || Math.Abs(determinant) < 0.35 * sx.Length * sz.Length)
        {
            double pixels = Math.Clamp(1.0 / GetWorldUnitsPerScreenPixel(center), 16.0, 120.0);
            sx = new Vector(Math.Cos(_yaw), Math.Sin(_yaw)) * pixels;
            sz = new Vector(-Math.Sin(_yaw), Math.Cos(_yaw)) * pixels;
            determinant = sx.X * sz.Y - sz.X * sx.Y;
        }
        _selectionDrag = new SelectionDragState
        {
            Kind = hit.Kind,
            Axis = hit.Axis,
            Side = hit.Side,
            StartA = a,
            StartB = b,
            StartPoint = point,
            ScreenAxis = hit.ScreenAxis,
            AxisLengthSquared = hit.AxisLengthSquared,
            ScreenXAxis = sx,
            ScreenZAxis = sz,
            ScreenBasisDeterminant = Math.Abs(determinant) < 0.001 ? 0 : determinant
        };
        _selectionDragTotal = new Vector();
        if (_isInteractive)
        {
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
        }
        FocusViewportForPointerInput();
    }

    private void ApplySelectionHandleDragDelta(Vector delta)
    {
        if (_selectionDrag is null) return;
        _selectionDragTotal += delta;
        UpdateSelectionHandleDrag(_selectionDragTotal);
    }

    private void EndSelectionHandleDrag()
    {
        if (_selectionDrag is null) return;
        _selectionDrag = null;
        _selectionDragTotal = new Vector();
        UpdateSelectionVisual();
        ScheduleAutosave();
    }

    private void UpdateSelectionHandleDrag(Vector mouseDelta)
    {
        if (_selectionDrag is not { } drag) return;
        Cell a = drag.StartA;
        Cell b = drag.StartB;
        if (drag.Kind == "resize")
        {
            int av = GetCellAxis(a, drag.Axis), bv = GetCellAxis(b, drag.Axis);
            bool editA = drag.Side > 0 ? av >= bv : av <= bv;
            int startCoord = editA ? av : bv;
            int otherCoord = editA ? bv : av;
            int steps = (int)Math.Round(Dot2D(mouseDelta, drag.ScreenAxis) / drag.AxisLengthSquared);
            int next = drag.Axis == "y"
                ? Math.Clamp(startCoord + steps, 0, WorldHeight - 1)
                : (int)Math.Clamp((long)startCoord + steps, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);
            next = drag.Side > 0 ? Math.Max(otherCoord, next) : Math.Min(otherCoord, next);
            if (editA) a = WithCellAxis(a, drag.Axis, next); else b = WithCellAxis(b, drag.Axis, next);
        }
        else if (drag.Kind == "move-axis")
        {
            int av = GetCellAxis(a, drag.Axis), bv = GetCellAxis(b, drag.Axis);
            int min = Math.Min(av, bv), max = Math.Max(av, bv);
            int steps = (int)Math.Round(Dot2D(mouseDelta, drag.ScreenAxis) / drag.AxisLengthSquared);
            steps = drag.Axis == "y"
                ? Math.Clamp(steps, -min, WorldHeight - 1 - max)
                : (int)Math.Clamp((long)steps, -MaxHorizontalBlockCoordinate - (long)min, MaxHorizontalBlockCoordinate - (long)max);
            a = WithCellAxis(a, drag.Axis, av + steps);
            b = WithCellAxis(b, drag.Axis, bv + steps);
        }
        else if (drag.Kind == "move" && drag.ScreenBasisDeterminant != 0)
        {
            int moveX = (int)Math.Round((mouseDelta.X * drag.ScreenZAxis.Y - mouseDelta.Y * drag.ScreenZAxis.X) / drag.ScreenBasisDeterminant);
            int moveZ = (int)Math.Round((drag.ScreenXAxis.X * mouseDelta.Y - drag.ScreenXAxis.Y * mouseDelta.X) / drag.ScreenBasisDeterminant);
            int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
            int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
            moveX = (int)Math.Clamp((long)moveX, -MaxHorizontalBlockCoordinate - (long)minX, MaxHorizontalBlockCoordinate - (long)maxX);
            moveZ = (int)Math.Clamp((long)moveZ, -MaxHorizontalBlockCoordinate - (long)minZ, MaxHorizontalBlockCoordinate - (long)maxZ);
            a = a with { X = a.X + moveX, Z = a.Z + moveZ };
            b = b with { X = b.X + moveX, Z = b.Z + moveZ };
        }
        _selectionA = a;
        _selectionB = b;
        UpdateSelectionInfo();
        UpdateSelectionVisual();
    }

    private static int GetCellAxis(Cell cell, string axis) => axis switch { "x" => cell.X, "y" => cell.Y, _ => cell.Z };

    private static Cell WithCellAxis(Cell cell, string axis, int value) => axis switch
    {
        "x" => cell with { X = value },
        "y" => cell with { Y = value },
        _ => cell with { Z = value }
    };

    private const int SelectionOperationSliceBudgetMilliseconds = 5;
    private const int SelectionOperationProgressIntervalMilliseconds = 80;
    private const int CustomShapeSelectionBatchSize = 256;

    private CancellationTokenSource? _selectionOperationCancellation;
    private Task? _selectionOperationTask;
    private bool _selectionShutdownWaitInProgress;
    private bool _selectionOperationInProgress;

    private sealed class SelectionOperationInterruptedException : Exception { }

    private void ApplySelection_Click(object sender, RoutedEventArgs e) =>
        StartSelectionOperation(
            (SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill");

    private void DeleteSelectedArea() => StartSelectionOperation("Clear");

    private void StartSelectionOperation(string action)
    {
        if (_selectionOperationInProgress) return;
        if (action is "Fill" or "Clear")
        {
            _selectionOperationTask = ApplySelectionOperationAsync(action);
            return;
        }

        RunBuildAction("Selection", () => ApplySelectionPattern(action));
    }

    private async Task ApplySelectionOperationAsync(string action)
    {
        if (_selectionOperationInProgress) return;
        if (_selectionA is null || _selectionB is null)
        {
            ShowStatus("Pick both selection corners first.");
            return;
        }

        Cell a = _selectionA.Value;
        Cell b = _selectionB.Value;
        int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        int minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        long width = (long)maxX - minX + 1;
        long height = (long)maxY - minY + 1;
        long depth = (long)maxZ - minZ + 1;
        long totalColumns = width * depth;
        long totalCustomCells = totalColumns * height;

        BlockDefinition selectedBlock = SelectedBlock;
        bool[]? customShape = selectedBlock.CustomShapeVoxels is { Length: 4096 } shape
            ? shape
            : null;
        bool customShapeFill = action == "Fill" && customShape is not null;
        if (customShapeFill && _isBuildingCustomBlock)
        {
            ShowStatus("Custom 3D blocks cannot be placed inside the 3D Block Maker.");
            return;
        }
        if (customShapeFill && !customShape!.Any(static occupied => occupied))
        {
            ShowStatus("The selected 3D block has no occupied voxels to fill.");
            return;
        }

        var cancellation = new CancellationTokenSource();
        _selectionOperationCancellation = cancellation;
        _selectionOperationInProgress = true;
        SelectionApplyButton.IsEnabled = false;
        SelectionOperationProgressPanel.Visibility = Visibility.Visible;
        CancelSelectionOperationButton.IsEnabled = true;
        SelectionOperationProgressText.Text = $"Preparing {action.ToLowerInvariant()}…";
        SelectionOperationProgressBar.IsIndeterminate = true;
        SelectionOperationProgressBar.Minimum = 0;
        SelectionOperationProgressBar.Maximum = Math.Max(1, customShapeFill ? totalCustomCells : totalColumns);
        SelectionOperationProgressBar.Value = 0;

        var primarySelectionChunks = new HashSet<RenderChunkKey>();
        var dirtySelectionChunks = new HashSet<RenderChunkKey>();
        var lightSourceSelectionChunks = new HashSet<RenderChunkKey>();
        var customShapeBatch = new List<Cell>(CustomShapeSelectionBatchSize);
        var customShapeFeedbackCells = new List<Cell>(64);
        long customShapePlacedCount = 0;
        long processedCustomCells = 0;
        long processedColumns = 0;
        long removedMicroCells = 0;
        bool compressedManifestChanged = false;
        bool canceled = false;
        bool interruptedByWorldEdit = false;
        UndoHistoryReservation? undoReservation = null;
        Exception? failure = null;
        long sliceStartedAt = Environment.TickCount64;
        long lastProgressUpdateAt = sliceStartedAt;

        void UpdateProgress(string message, long completed, long total, bool indeterminate)
        {
            SelectionOperationProgressText.Text = message;
            SelectionOperationProgressBar.IsIndeterminate = indeterminate;
            if (!indeterminate)
            {
                SelectionOperationProgressBar.Maximum = Math.Max(1, total);
                SelectionOperationProgressBar.Value = Math.Clamp((double)completed, 0, SelectionOperationProgressBar.Maximum);
            }
        }

        async Task YieldToDispatcherIfNeededAsync(
            string message, long completed, long total, bool indeterminate)
        {
            long now = Environment.TickCount64;
            if (now - sliceStartedAt < SelectionOperationSliceBudgetMilliseconds)
                return;

            if (now - lastProgressUpdateAt >= SelectionOperationProgressIntervalMilliseconds)
            {
                UpdateProgress(message, completed, total, indeterminate);
                lastProgressUpdateAt = now;
            }

            long revisionBeforeYield = _voxelRevision;
            await Dispatcher.Yield(DispatcherPriority.Background);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_voxelRevision != revisionBeforeYield)
                throw new SelectionOperationInterruptedException();

            sliceStartedAt = Environment.TickCount64;
        }

        async Task ClearSmallVoxelsInSelectionAsync(string operationText)
        {
            if (!_smallVoxels.HasAny) return;

            UpdateProgress($"{operationText}: {removedMicroCells:N0} removed", 0, 1, true);
            cancellation.Token.ThrowIfCancellationRequested();

            var microSelectionBounds = new MicroVoxelRegionBounds(
                checked((int)((long)minX * 16L)),
                checked((int)((long)minY * 16L)),
                checked((int)((long)minZ * 16L)),
                checked((int)((long)maxX * 16L + 15L)),
                checked((int)((long)maxY * 16L + 15L)),
                checked((int)((long)maxZ * 16L + 15L)));

            // Remove descriptor-backed cells as one bounded cuboid subtraction.
            // Do not materialize each 16³ page of a large repeated region merely
            // because every parent block in this selection is being replaced.
            IReadOnlyList<MicroVoxelRegionDescriptor> compressed =
                _smallVoxels.CaptureCompressedRegions(microSelectionBounds);
            var removedCompressedBounds = new List<MicroVoxelRegionBounds>();
            long expectedCompressedRemoval = 0;
            foreach (MicroVoxelRegionDescriptor descriptor in compressed)
            {
                if (!descriptor.Bounds.TryIntersect(
                    microSelectionBounds, out MicroVoxelRegionBounds intersection))
                    continue;
                long occupied = descriptor.CountOccupied(intersection);
                if (occupied == 0) continue;
                expectedCompressedRemoval = checked(expectedCompressedRemoval + occupied);
                removedCompressedBounds.Add(intersection);
            }

            long removedCompressed = _smallVoxels.RemoveCompressedRegion(microSelectionBounds);
            if (removedCompressed != expectedCompressedRemoval)
                throw new InvalidOperationException(
                    $"Compressed selection removal count mismatch. Expected {expectedCompressedRemoval}, removed {removedCompressed}.");

            if (removedCompressed > 0)
            {
                // Record the backing-store mutation before any projection or render
                // bookkeeping can fail. The finalizer must still commit the snapshot
                // and autosave if a later derived-state update throws.
                removedMicroCells += removedCompressed;
                compressedManifestChanged = true;
                _chunkManifestRevision++;

                foreach (MicroVoxelRegionBounds bounds in removedCompressedBounds)
                    _microCollisionOccupancy.ClearOccupiedBox(
                        new Cell(bounds.MinX, bounds.MinY, bounds.MinZ),
                        new Cell(bounds.MaxX, bounds.MaxY, bounds.MaxZ));

                // The descriptor store changed even when no render chunk is resident
                // or inside the camera candidate window. Keep cache publication
                // independent from whether the changed bounds yield resident chunks.
                AccumulateCompressedMicroRegionChunkKeys(
                    removedCompressedBounds, primarySelectionChunks, dirtySelectionChunks);

                await YieldToDispatcherIfNeededAsync(
                    $"{operationText}: {removedMicroCells:N0} removed",
                    removedMicroCells, 1, true);
            }

            // Then clear only the materialized pages. This iterator is independent
            // of compressed descriptors elsewhere in the world and does not
            // allocate a page list or expand descriptor content.
            foreach (MicroCell cell in _smallVoxels.EnumerateMaterializedBlockRegion(
                new Cell(minX, minY, minZ), new Cell(maxX, maxY, maxZ)))
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (RemoveSmallVoxel(cell))
                {
                    AddMicroCellChunkKey(cell, primarySelectionChunks, dirtySelectionChunks);
                    removedMicroCells++;
                }

                await YieldToDispatcherIfNeededAsync(
                    $"{operationText}: {removedMicroCells:N0} removed",
                    removedMicroCells, 1, true);
            }
        }

        void FlushCustomShapeBatch()
        {
            if (customShapeBatch.Count == 0) return;

            ApplyPlaceCentersBatch(
                customShapeBatch,
                immediateBuild: false,
                captureUndo: false,
                selectedOverride: selectedBlock,
                deferSideEffects: true,
                onApplied: applied =>
                {
                    customShapePlacedCount += applied.Count;
                    int lastChangedChunkY = int.MinValue;
                    for (int i = 0; i < applied.Count; i++)
                    {
                        // A custom-shape batch can span many X/Z columns, so reset
                        // the vertical-span optimization for each independently placed cell.
                        lastChangedChunkY = int.MinValue;
                        RecordSelectionChunkChange(
                            applied[i], primarySelectionChunks, dirtySelectionChunks,
                            lightSourceSelectionChunks, false, ref lastChangedChunkY);
                        if (customShapeFeedbackCells.Count < 64)
                            customShapeFeedbackCells.Add(applied[i]);
                    }
                });
            customShapeBatch.Clear();
        }

        BeginAutosaveBatch();
        try
        {
            // Let WPF paint the progress/cancel controls before the undo snapshot
            // and the first storage batch begin.
            await Dispatcher.Yield(DispatcherPriority.Background);
            cancellation.Token.ThrowIfCancellationRequested();
            WorldEditHistorySnapshot undoSnapshot = CaptureWorldEditHistorySnapshot();
            undoReservation = _editHistory.ReserveUndo(undoSnapshot);

            // Both Fill and Clear replace the full selected parent-block volumes.
            // Remove compressed microvoxel occupancy in bounded descriptor space
            // before the block write loop can trigger page-by-page copy-on-write.
            if (action is "Fill" or "Clear")
            {
                string operationText = action == "Fill"
                    ? "Replacing small blocks"
                    : "Clearing small blocks";
                await ClearSmallVoxelsInSelectionAsync(operationText);
            }

            if (customShapeFill)
            {
                UpdateProgress("Filling custom 3D blocks: 0%", 0, totalCustomCells, false);
                for (long x = minX; x <= maxX; x++)
                for (long y = minY; y <= maxY; y++)
                for (long z = minZ; z <= maxZ; z++)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var cell = new Cell((int)x, (int)y, (int)z);
                    if (InBounds(cell))
                        customShapeBatch.Add(cell);

                    processedCustomCells++;
                    if (customShapeBatch.Count >= CustomShapeSelectionBatchSize)
                        FlushCustomShapeBatch();

                    await YieldToDispatcherIfNeededAsync(
                        $"Filling custom 3D blocks: {processedCustomCells:N0} / {totalCustomCells:N0}",
                        processedCustomCells, totalCustomCells, false);
                }

                FlushCustomShapeBatch();
            }
            else
            {
                if (action == "Fill")
                {
                    UpdateProgress($"Fill: 0 / {totalColumns:N0} columns", 0, totalColumns, false);
                    for (long column = 0; column < totalColumns; column++)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        int x = minX + (int)(column / depth);
                        int z = minZ + (int)(column % depth);
                        SetVerticalVoxelSpan(
                            x, z, minY, (int)height, selectedBlock,
                            primarySelectionChunks, dirtySelectionChunks, lightSourceSelectionChunks);

                        processedColumns = column + 1;
                        await YieldToDispatcherIfNeededAsync(
                            $"Fill: {processedColumns:N0} / {totalColumns:N0} columns",
                            processedColumns, totalColumns, false);
                    }
                }
                else
                {
                    UpdateProgress("Clearing occupied vertical spans: 0", 0, 1, true);
                    foreach (RleVoxelSpan span in _voxels.EnumerateOccupiedSpansInRegion(
                        minX, maxX, minY, maxY + 1, minZ, maxZ))
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        RemoveVerticalVoxelSpan(
                            span.X, span.Z, span.StartY, span.Length,
                            primarySelectionChunks, dirtySelectionChunks, lightSourceSelectionChunks,
                            knownOccupiedSpan: true);

                        processedColumns++;
                        await YieldToDispatcherIfNeededAsync(
                            $"Clearing occupied spans: {processedColumns:N0}",
                            processedColumns, 1, true);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (SelectionOperationInterruptedException)
        {
            interruptedByWorldEdit = true;
        }
        catch (Exception exception)
        {
            failure = exception;
            System.Diagnostics.Trace.WriteLine($"Selection {action} failed: {exception}");
        }
        finally
        {
            bool changed = SelectionEditCommitRules.HasChanges(
                dirtySelectionChunks.Count, removedMicroCells, customShapePlacedCount);
            if (undoReservation is UndoHistoryReservation reservation)
            {
                if (changed)
                    _editHistory.CommitUndo(reservation);
                else
                    _editHistory.DiscardUndo(reservation);
            }

            // Schedule persistence before refreshing derived render state. A refresh
            // exception must not leave already-applied world edits without autosave.
            if (changed)
            {
                try { ScheduleAutosave(); }
                catch (Exception exception)
                {
                    failure ??= exception;
                    System.Diagnostics.Trace.WriteLine($"Selection {action} autosave scheduling failed: {exception}");
                }
            }

            try
            {
                if (compressedManifestChanged)
                    UpdateChunkVisibility();

                if (customShapeFill && changed)
                {
                    RefreshChunksForDirtyChunkKeys(
                        primarySelectionChunks, dirtySelectionChunks, lightSourceSelectionChunks);
                    if (customShapeFeedbackCells.Count > 0)
                        EmitEditFeedback(customShapeFeedbackCells, placing: true);
                }
                else if (!customShapeFill && dirtySelectionChunks.Count > 0)
                {
                    RefreshChunksForDirtyChunkKeys(
                        primarySelectionChunks, dirtySelectionChunks, lightSourceSelectionChunks);
                }

                UpdateSelectionInfo();
                UpdateSelectionVisual();
                UpdateStats();
            }
            catch (Exception exception)
            {
                failure ??= exception;
                System.Diagnostics.Trace.WriteLine($"Selection {action} finalization failed: {exception}");
            }

            _selectionOperationCancellation = null;
            _selectionOperationTask = null;
            _selectionOperationInProgress = false;
            SelectionApplyButton.IsEnabled = true;
            SelectionOperationProgressPanel.Visibility = Visibility.Collapsed;
            SelectionOperationProgressBar.IsIndeterminate = false;
            CancelSelectionOperationButton.IsEnabled = true;
            cancellation.Dispose();
            EndAutosaveBatch();

            if (failure is not null)
                ShowStatus($"Selection {action.ToLowerInvariant()} failed: {failure.Message}");
            else if (interruptedByWorldEdit)
                ShowStatus($"Stopped {action.ToLowerInvariant()} because the world changed. Completed changes were kept and can be undone.");
            else if (canceled && changed)
                ShowStatus($"Canceled {action.ToLowerInvariant()} after partial changes. Use Undo to revert them.");
            else if (canceled)
                ShowStatus("Selection operation canceled.");
            else
                ShowStatus($"Applied {action.ToLowerInvariant()} to selection.");
        }
    }

    private void CancelSelectionOperation_Click(object sender, RoutedEventArgs e)
    {
        _selectionOperationCancellation?.Cancel();
        CancelSelectionOperationButton.IsEnabled = false;
        SelectionOperationProgressText.Text = "Canceling after the current batch…";
    }

    private void ApplySelectionPattern(string action)
    {
        if (_selectionA is null || _selectionB is null)
        {
            ShowStatus("Pick both selection corners first.");
            return;
        }

        var a = _selectionA.Value;
        var b = _selectionB.Value;
        int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        int minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        WorldEditHistorySnapshot undoSnapshot = CaptureWorldEditHistorySnapshot();
        var changedCells = new List<Cell>();

        try
        {
            for (int x = minX; x <= maxX; x++)
            for (int y = minY; y <= maxY; y++)
            for (int z = minZ; z <= maxZ; z++)
            {
                bool ex = x == minX || x == maxX;
                bool ey = y == minY || y == maxY;
                bool ez = z == minZ || z == maxZ;
                bool shell = ex || ey || ez;
                bool edge = (ex && ey) || (ex && ez) || (ey && ez);
                bool checker = ((x - minX) + (y - minY) + (z - minZ)) % 2 == 0;
                var cell = new Cell(x, y, z);
                bool occupied = _voxels.ContainsKey(cell);
                bool write = action switch
                {
                    "Replace" => occupied,
                    "Hollow" => shell,
                    "Walls" => ex || ez,
                    "Ceiling" => y == maxY,
                    "Frame" => edge,
                    "Pillars" => ex && ez,
                    "Checkerboard" => checker,
                    _ => false
                };
                if (!write || (action == "Replace" && !occupied)) continue;
                if (SetVoxelChanged(cell, SelectedBlock)) changedCells.Add(cell);
            }
        }
        finally
        {
            // Push only after observing a real mutation, while retaining the
            // pre-edit snapshot so a no-op preset preserves redo history.
            if (changedCells.Count > 0)
            {
                _editHistory.PushUndo(undoSnapshot);
                try
                {
                    RefreshChunksForCells(changedCells);
                }
                finally
                {
                    // Persist partial pattern edits even if derived chunk refresh fails.
                    ScheduleAutosave();
                }
            }
        }

        ShowStatus(changedCells.Count == 0
            ? "Selection pattern made no changes."
            : $"Applied {action.ToLowerInvariant()} to selection.");
    }

}
