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
    /// <summary>
    /// The pointer or something the preview depends on changed; it is rebuilt with the
    /// next frame. The interval is unused: every change goes through the same flush.
    /// </summary>
    private void UpdatePreview(Point point, double minimumIntervalMilliseconds = 8)
    {
        _lastPreviewPoint = point;
        InvalidatePreview();
    }

    private void RebuildPreview(Point point)
    {
        if (_strokeActive)
        {
            CancelConnectedPreviewRequest();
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
                CoordinatesLabel.Text = selectionHit is null ? "" : $"X {selectionHit.Cell.X}  Y {selectionHit.Cell.Y}  Z {selectionHit.Cell.Z}";
            }
            return;
        }
        if (_activeTab == "attributes")
        {
            CancelConnectedPreviewRequest();
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            var attributeHit = GetHit(point);
            CoordinatesLabel.Text = attributeHit is null ? "" : $"X {attributeHit.Cell.X}  Y {attributeHit.Cell.Y}  Z {attributeHit.Cell.Z}";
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
            ClearPreviewGeometry();
            CoordinatesLabel.Text = "";
            return;
        }

        if (_smallBlocksMode)
        {
            CancelConnectedPreviewRequest();
            if (hit.SmallCell is not { } hitMicro)
            {
                ClearPreviewGeometry();
                CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}";
                return;
            }

            MicroCell microTarget = _brushMode == "Paint"
                ? hitMicro
                : ResolveAdjacentMicroCell(hit, point, out _);
            ShowMicroPreview(CanPlaceMicro(microTarget) ? [microTarget] : []);
            CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}  \u00B7  1/16";
            return;
        }

        if (IsConnectedBlockTarget(hit))
        {
            UpdateConnectedGroupPreview(hit!.Cell);
            return;
        }

        CancelConnectedPreviewRequest();

        // The same on a block and on the floor: what a click would build, and what it aims at.
        Cell? aimed = !hit.IsFloor && _voxels.ContainsKey(hit.Cell) ? hit.Cell : null;
        HashSet<Cell> cells = ResolvePlaceTarget(point, hit) is Cell target
            ? ResolvePlacement(PlacementCandidates(target)).Cells
            : [];
        ShowEditPreview(cells, aimed, placingBlock: true);
        CoordinatesLabel.Text = $"X {hit.Cell.X}  Y {hit.Cell.Y}  Z {hit.Cell.Z}";
    }

    private void UpdateDrawingPlanePreview(Point point)
    {
        if (GetDrawingPlaneTarget(point) is not Cell target)
        {
            ClearPreviewGeometry();
            CoordinatesLabel.Text = "";
            return;
        }

        ShowEditPreview(ResolvePlacement(PlacementCandidates(target)).Cells, aimed: null, placingBlock: true);
        CoordinatesLabel.Text = $"DRAW \u00B7 X {target.X}  Y {target.Y}  Z {target.Z}";
    }

}
