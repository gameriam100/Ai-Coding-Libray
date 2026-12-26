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
    private void UpdatePreview(Point point, double minimumIntervalMilliseconds = 8)
    {
        _lastPreviewPoint = point;
        var previewNow = DateTime.UtcNow;
        if ((previewNow - _lastPreviewBuild).TotalMilliseconds < minimumIntervalMilliseconds) return;
        _lastPreviewBuild = previewNow;
        if (_strokeActive)
        {
            CancelConnectedPreviewRequest();
            // Pointer events can arrive faster than a full active-stroke preview
            // rebuild. Coalesce them to the normal hover-preview cadence.
            UpdateActiveStrokePreview();
            return;
        }
        if (_ghostClip is not null)
        {
            CancelConnectedPreviewRequest();
            UpdateGhostPreview(point);
            return;
        }
        if (IsSelectionToolActive())
        {
            CancelConnectedPreviewRequest();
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
            CancelConnectedPreviewRequest();
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            var attributeHit = GetHit(point);
            CoordinatesLabel.Text = attributeHit is null ? "—" : $"X {attributeHit.Cell.X}  Y {attributeHit.Cell.Y}  Z {attributeHit.Cell.Z}";
            return;
        }

        if (BuildInteractionRules.ShouldUseDrawingPlanePreview(
            _brushMode == "Drawing", _smallBlocksMode, _drawingAxis is not null))
        {
            CancelConnectedPreviewRequest();
            UpdateDrawingPlanePreview(point);
            return;
        }

        var hit = GetHit(point);
        if (_smallBlocksMode && _rightDragging && _smallPlaceStrokeCells.Count > 0)
        {
            CancelConnectedPreviewRequest();
            UpdateSmallPlaceStrokePreview();
            return;
        }
        if (hit is null)
        {
            CancelConnectedPreviewRequest();
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            CoordinatesLabel.Text = "—";
            return;
        }

        if (_smallBlocksMode)
        {
            CancelConnectedPreviewRequest();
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
            ushort selectedMaterialId = _materials.GetId(PlacementBlock);
            bool alreadySelected = !expandingLargeBlock &&
                _smallVoxels.TryGetValue(microTarget, out ushort existingMaterial) &&
                existingMaterial == selectedMaterialId;
            bool playerBlocked = IsPlayerIntersectingMicroCell(microTarget);
            bool valid = !alreadySelected && !playerBlocked;
            string microSignature = $"micro:{microTarget.X},{microTarget.Y},{microTarget.Z}|{hitMicro.X},{hitMicro.Y},{hitMicro.Z}|{_voxelRevision}|{PlacementBlock.Id}|{_brushMode}|{_cameraEye.X:0.###},{_cameraEye.Y:0.###},{_cameraEye.Z:0.###}|{expandingLargeBlock}|{playerBlocked}|{assisted}";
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

        if (IsConnectedBlockTarget(hit))
        {
            UpdateConnectedGroupPreview(hit!.Cell);
            return;
        }

        CancelConnectedPreviewRequest();

        if (_brushMode == "Vanilla" && !_strokeActive && !hit.IsFloor && _voxels.ContainsKey(hit.Cell))
        {
            _lastPreviewSignature = null;
            float[] hovered = BuildPreviewSurfaceVertices(
                new HashSet<Cell> { hit.Cell }, PreviewValidColor,
                new HashSet<Cell>(), PreviewInvalidColor,
                new HashSet<Cell>(), PreviewWarningColor,
                includeInternalCellEdges: true);
            SetPreviewGeometry(NeedsBlockGhost && ResolvePlaceTarget(point, hit) is { } next && InBounds(next) && CanPlaceCell(next)
                ? WithBlockGhost(hovered, [next])
                : hovered);
            CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}";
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
        string previewSignature = $"{target.Value.X},{target.Value.Y},{target.Value.Z}|{faceSignature}|{PlacementBlock.Id}|{_brushMode}|{_brushShape}|{_brushSize}|{_drawingAxis}|{_voxelRevision}|{_isInteractive}|{true}|{assistedPlacement}";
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
                ? _voxels.TryGetValue(cell, out var paintExisting) && paintExisting.Id != PlacementBlock.Id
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
        SetPreviewGeometry(_brushMode == "Paint" ? surfaceVertices : WithBlockGhost(surfaceVertices, validCells.Concat(warningCells)));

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

    private void UpdateDrawingPlanePreview(Point point)
    {
        Cell? target = GetDrawingPlaneTarget(point);
        if (target is not Cell drawingTarget)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            CoordinatesLabel.Text = "—";
            return;
        }

        string signature =
            $"drawing:{drawingTarget.X},{drawingTarget.Y},{drawingTarget.Z}|{_drawingAxis}|{_drawingPlaneCoordinate:0.###}|{_brushShape}|{_brushSize}|{PlacementBlock.Id}|{_voxelRevision}|{_buildViewMode}";
        if (signature == _lastPreviewSignature)
        {
            CoordinatesLabel.Text = $"DRAW · X {drawingTarget.X}  Y {drawingTarget.Y}  Z {drawingTarget.Z}";
            return;
        }
        _lastPreviewSignature = signature;

        var validCells = new HashSet<Cell>();
        var invalidCells = new HashSet<Cell>();
        foreach (Cell cell in GetBrushCells(drawingTarget).Distinct())
        {
            if (InBounds(cell) && CanPlaceCell(cell))
                validCells.Add(cell);
            else
                invalidCells.Add(cell);
        }

        SetPreviewGeometry(WithBlockGhost(BuildPreviewSurfaceVertices(
            validCells, PreviewValidColor,
            invalidCells, PreviewInvalidColor,
            null, PreviewWarningColor,
            includeInternalCellEdges: true), validCells));

        bool previewValid = invalidCells.Count == 0 && validCells.Count > 0;
        CoordinatesLabel.Text = $"DRAW · X {drawingTarget.X}  Y {drawingTarget.Y}  Z {drawingTarget.Z}";
        ModeLabelText(previewValid);
    }

}
