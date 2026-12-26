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
    private void UpdateActiveStrokePreview()
    {
        if (!_strokeActive) return;
        // Placement strokes remain previews until the pointer is released.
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
                    ? _voxels.TryGetValue(cell, out var existing) && existing.Id != PlacementBlock.Id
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
        ushort selectedMaterialId = _materials.GetId(PlacementBlock);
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

    private void CancelConnectedPreviewRequest()
    {
        if (_connectedPreviewCancellation is null &&
            _connectedPreviewPendingSeed is null &&
            _connectedPreviewPendingSourceId is null)
            return;

        _connectedPreviewGeneration++;
        CancellationTokenSource? cancellation = _connectedPreviewCancellation;
        _connectedPreviewCancellation = null;
        _connectedPreviewPendingSeed = null;
        _connectedPreviewPendingRevision = -1;
        _connectedPreviewPendingSourceId = null;
        cancellation?.Cancel();
    }

    private void UpdateConnectedGroupPreview(Cell seed)
    {
        if (!_voxels.TryGetValue(seed, out BlockDefinition? source) || source is null)
        {
            CancelConnectedPreviewRequest();
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }

        // Snapshot cloning is synchronous because the live RLE world is UI-owned.
        // Reuse the current worker request while the pointer moves over the same
        // block type and world revision; the worker verifies that its component
        // contains the latest hovered seed before publishing the outline.
        if (_connectedPreviewCancellation is not null &&
            BuildInteractionRules.ShouldReuseConnectedPreviewRequest(
                _connectedPreviewPendingRevision, _voxelRevision,
                _connectedPreviewPendingSourceId, source.Id))
        {
            _connectedPreviewPendingSeed = seed;
            CoordinatesLabel.Text = "CONNECTED · SCANNING";
            ModeLabelText(false);
            return;
        }

        if (_connectedPreviewCancellation is not null ||
            _connectedPreviewPendingSeed is not null)
            CancelConnectedPreviewRequest();

        string signature = $"connected-group:{source.Id}|{_voxelRevision}";
        if (_connectedPreviewRevision == _voxelRevision &&
            _connectedPreviewSourceId == source.Id &&
            _connectedPreviewCells.Contains(seed))
        {
            if (signature != _lastPreviewSignature)
            {
                var cached = new ConnectedComponentResult(
                    _connectedPreviewCells,
                    _connectedPreviewMinX, _connectedPreviewMinY, _connectedPreviewMinZ,
                    _connectedPreviewMaxX, _connectedPreviewMaxY, _connectedPreviewMaxZ);
                StartConnectedGroupPreviewBuild(seed, source.Id, _voxelRevision, null, cached, clearCurrentGeometry: false);
            }
            CoordinatesLabel.Text = $"CONNECTED · {_connectedPreviewCells.Count:N0} BLOCKS · LMB BREAK · RMB REPLACE";
            ModeLabelText(_connectedPreviewCells.Count > 0);
            return;
        }

        RleVoxelWorld.Snapshot snapshot = _voxels.CaptureSnapshot();
        if (!snapshot.TryGetValue(seed, out BlockDefinition? snapshotSource) ||
            snapshotSource is null || snapshotSource.Id != source.Id)
        {
            CancelConnectedPreviewRequest();
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }

        StartConnectedGroupPreviewBuild(seed, source.Id, _voxelRevision, snapshot, null, clearCurrentGeometry: true);
        CoordinatesLabel.Text = "CONNECTED · SCANNING";
        ModeLabelText(false);
    }

    private void StartConnectedGroupPreviewBuild(
        Cell seed,
        string sourceId,
        long revision,
        RleVoxelWorld.Snapshot? snapshot,
        ConnectedComponentResult? cachedComponent,
        bool clearCurrentGeometry)
    {
        CancelConnectedPreviewRequest();
        var cancellation = new CancellationTokenSource();
        long generation = ++_connectedPreviewGeneration;
        _connectedPreviewCancellation = cancellation;
        _connectedPreviewPendingSeed = seed;
        _connectedPreviewPendingRevision = revision;
        _connectedPreviewPendingSourceId = sourceId;
        if (clearCurrentGeometry)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
        }
        _ = BuildConnectedGroupPreviewAsync(
            seed, sourceId, revision, generation, snapshot, cachedComponent, cancellation);
    }

    private async Task BuildConnectedGroupPreviewAsync(
        Cell seed,
        string sourceId,
        long revision,
        long generation,
        RleVoxelWorld.Snapshot? snapshot,
        ConnectedComponentResult? cachedComponent,
        CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            ConnectedComponentResult component = cachedComponent ??
                await Task.Run(
                    () => ResolveConnectedComponent(snapshot!, seed, sourceId, token), token)
                    .ConfigureAwait(false);

            Cell? retrySeed = null;
            bool componentMatchesCurrentHover = await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested ||
                    generation != _connectedPreviewGeneration ||
                    revision != _voxelRevision ||
                    _connectedPreviewPendingRevision != revision ||
                    _connectedPreviewPendingSourceId != sourceId ||
                    _connectedPreviewPendingSeed is not Cell pendingSeed)
                    return false;

                if (component.Cells.Contains(pendingSeed))
                    return true;

                retrySeed = pendingSeed;
                if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
                {
                    _connectedPreviewCancellation = null;
                    _connectedPreviewPendingSeed = null;
                    _connectedPreviewPendingRevision = -1;
                    _connectedPreviewPendingSourceId = null;
                }
                return false;
            }, DispatcherPriority.Render).Task.ConfigureAwait(false);

            if (!componentMatchesCurrentHover)
            {
                if (retrySeed is Cell nextSeed)
                    await Dispatcher.InvokeAsync(
                        () => UpdateConnectedGroupPreview(nextSeed),
                        DispatcherPriority.Render).Task.ConfigureAwait(false);
                return;
            }

            double width = await Dispatcher.InvokeAsync(
                () => GetConnectedComponentOutlineWidth(component),
                DispatcherPriority.Render).Task.ConfigureAwait(false);

            float[] vertices = await Task.Run(
                () => BuildConnectedGroupOutlinePreviewVertices(component.Cells, width, token), token)
                .ConfigureAwait(false);

            Cell? retryAfterBuild = null;
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested ||
                    generation != _connectedPreviewGeneration ||
                    revision != _voxelRevision ||
                    _connectedPreviewPendingRevision != revision ||
                    _connectedPreviewPendingSourceId != sourceId ||
                    _connectedPreviewPendingSeed is not Cell pendingSeed)
                    return;

                if (!component.Cells.Contains(pendingSeed))
                {
                    retryAfterBuild = pendingSeed;
                    if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
                    {
                        _connectedPreviewCancellation = null;
                        _connectedPreviewPendingSeed = null;
                        _connectedPreviewPendingRevision = -1;
                        _connectedPreviewPendingSourceId = null;
                    }
                    return;
                }

                _connectedPreviewCells = component.Cells;
                _connectedPreviewMinX = component.MinX;
                _connectedPreviewMinY = component.MinY;
                _connectedPreviewMinZ = component.MinZ;
                _connectedPreviewMaxX = component.MaxX;
                _connectedPreviewMaxY = component.MaxY;
                _connectedPreviewMaxZ = component.MaxZ;
                _connectedPreviewSourceId = sourceId;
                _connectedPreviewRevision = revision;
                if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
                {
                    _connectedPreviewCancellation = null;
                    _connectedPreviewPendingSeed = null;
                    _connectedPreviewPendingRevision = -1;
                    _connectedPreviewPendingSourceId = null;
                }
                _lastPreviewSignature = $"connected-group:{sourceId}|{revision}";
                SetPreviewGeometry(vertices);
                CoordinatesLabel.Text = $"CONNECTED · {_connectedPreviewCells.Count:N0} BLOCKS · LMB BREAK · RMB REPLACE";
                ModeLabelText(_connectedPreviewCells.Count > 0);
            }, DispatcherPriority.Render).Task.ConfigureAwait(false);

            if (retryAfterBuild is Cell retry)
                await Dispatcher.InvokeAsync(
                    () => UpdateConnectedGroupPreview(retry),
                    DispatcherPriority.Render).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (generation == _connectedPreviewGeneration)
                    {
                        _connectedPreviewPendingSeed = null;
                        _connectedPreviewPendingRevision = -1;
                        _connectedPreviewPendingSourceId = null;
                        ShowStatus($"Connected preview failed: {exception.Message}");
                    }
                }, DispatcherPriority.Background).Task.ConfigureAwait(false);
            }
            catch (InvalidOperationException) { }
        }
        finally
        {
            if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
            {
                _connectedPreviewCancellation = null;
                _connectedPreviewPendingSeed = null;
                _connectedPreviewPendingRevision = -1;
                _connectedPreviewPendingSourceId = null;
            }
            cancellation.Dispose();
        }
    }
}
