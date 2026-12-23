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
        // Blocks now appear at once, so only Drawing mode still needs a placement ghost.
        if (_strokeIsPlacement && _brushMode != "Drawing")
        {
            _strokePreviewRefreshPending = false;
            SetPreviewGeometry(Array.Empty<float>());
            return;
        }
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

}
