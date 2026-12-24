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

    private void CancelConnectedPreviewRequest()
    {
        if (_connectedPreviewCancellation is null && _connectedPreviewPendingSeed is null)
            return;

        _connectedPreviewGeneration++;
        CancellationTokenSource? cancellation = _connectedPreviewCancellation;
        _connectedPreviewCancellation = null;
        _connectedPreviewPendingSeed = null;
        _connectedPreviewPendingRevision = -1;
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

        if (_connectedPreviewRevision == _voxelRevision &&
            _connectedPreviewSourceId == source.Id &&
            _connectedPreviewCells.Contains(seed))
        {
            CancelConnectedPreviewRequest();
            string cachedSignature = $"connected-group:{source.Id}|{SelectedBlock.Id}|{_voxelRevision}";
            if (cachedSignature != _lastPreviewSignature)
            {
                _lastPreviewSignature = cachedSignature;
                SetPreviewGeometry(BuildPreviewSurfaceVertices(
                    _connectedPreviewCells, PreviewValidColor,
                    new HashSet<Cell>(), PreviewInvalidColor,
                    includeInternalCellEdges: false));
            }
            CoordinatesLabel.Text = $"CONNECTED · {_connectedPreviewCells.Count:N0} BLOCKS · LMB BREAK · RMB REPLACE";
            ModeLabelText(_connectedPreviewCells.Count > 0);
            return;
        }

        if (_connectedPreviewPendingSeed == seed &&
            _connectedPreviewPendingRevision == _voxelRevision &&
            _connectedPreviewCancellation is not null)
        {
            CoordinatesLabel.Text = "CONNECTED · SCANNING";
            ModeLabelText(false);
            return;
        }

        CancelConnectedPreviewRequest();
        RleVoxelWorld.Snapshot snapshot = _voxels.CaptureSnapshot();
        if (!snapshot.TryGetValue(seed, out BlockDefinition? snapshotSource) ||
            snapshotSource is null || snapshotSource.Id != source.Id)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }

        var cancellation = new CancellationTokenSource();
        long generation = ++_connectedPreviewGeneration;
        long revision = _voxelRevision;
        _connectedPreviewCancellation = cancellation;
        _connectedPreviewPendingSeed = seed;
        _connectedPreviewPendingRevision = revision;
        _lastPreviewSignature = null;
        ClearPreviewGeometry();
        CoordinatesLabel.Text = "CONNECTED · SCANNING";
        ModeLabelText(false);
        _ = ResolveConnectedGroupPreviewAsync(snapshot, seed, source.Id, revision, generation, cancellation);
    }

    private async Task ResolveConnectedGroupPreviewAsync(
        RleVoxelWorld.Snapshot snapshot,
        Cell seed,
        string sourceId,
        long revision,
        long generation,
        CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            Cell[] cells = await Task.Run(
                () => ResolveConnectedComponent(snapshot, seed, sourceId, token), token).ConfigureAwait(false);

            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested ||
                    generation != _connectedPreviewGeneration ||
                    revision != _voxelRevision ||
                    _connectedPreviewPendingSeed != seed)
                    return;

                _connectedPreviewCells.Clear();
                _connectedPreviewCells.UnionWith(cells);
                _connectedPreviewSourceId = sourceId;
                _connectedPreviewRevision = revision;
                _connectedPreviewPendingSeed = null;
                _connectedPreviewPendingRevision = -1;
                _lastPreviewSignature = $"connected-group:{sourceId}|{SelectedBlock.Id}|{revision}";
                SetPreviewGeometry(BuildPreviewSurfaceVertices(
                    _connectedPreviewCells, PreviewValidColor,
                    new HashSet<Cell>(), PreviewInvalidColor,
                    includeInternalCellEdges: false));
                CoordinatesLabel.Text = $"CONNECTED · {_connectedPreviewCells.Count:N0} BLOCKS · LMB BREAK · RMB REPLACE";
                ModeLabelText(_connectedPreviewCells.Count > 0);
            }, DispatcherPriority.Render).Task.ConfigureAwait(false);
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
            }
            cancellation.Dispose();
        }
    }

}
