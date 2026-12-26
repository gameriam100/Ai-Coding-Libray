using System.Windows;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

/// <summary>A click that builds nothing shows where it was refused: a short red outline.</summary>
public partial class MainWindow
{
    private const double RefusedOutlineMilliseconds = 300;
    private const int MaximumRefusedCells = 4096;
    private PreviewEdge[] _refusedOutline = [];
    private DispatcherTimer? _refusedTimer;

    /// <summary>Not around the head: an outline there would cover the whole view.</summary>
    private Cell? HeadCell() => _isInteractive
        ? new Cell((int)Math.Floor(_cameraEye.X), (int)Math.Floor(_cameraEye.Y), (int)Math.Floor(_cameraEye.Z))
        : null;

    private void ShowRefused(IEnumerable<Cell> cells)
    {
        Cell? head = HeadCell();
        HashSet<Cell> shown = cells.Where(cell => cell != head).Take(MaximumRefusedCells).ToHashSet();
        if (shown.Count == 0) return;
        ShowRefusedOutline(shown);
    }

    /// <summary>The cell a click beyond reach (or off the locked face) asked for.</summary>
    private void ShowRefusedAt(HitInfo hit, Point point)
    {
        ShowStatus("Too far");
        if (hit.IsFloor || _brushMode == "Paint" || GetRay(point) is not { } ray)
        {
            ShowRefused([hit.Cell]);
            return;
        }
        Vector3D normal = ResolveHitFaceNormal(hit, ray.Direction);
        ShowRefused([new Cell(hit.Cell.X + (int)Math.Round(normal.X), hit.Cell.Y + (int)Math.Round(normal.Y),
            hit.Cell.Z + (int)Math.Round(normal.Z))]);
    }

    private void ShowRefusedOutline(IReadOnlySet<Cell> cells)
    {
        _refusedOutline = PreviewMesh.Outline(cells, PreviewLineColor(PreviewRefusedColor)).ToArray();
        _refusedTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(RefusedOutlineMilliseconds),
            DispatcherPriority.Render, (_, _) =>
            {
                _refusedTimer!.Stop();
                _refusedOutline = [];
                PublishOverlays();
            }, Dispatcher);
        _refusedTimer.Stop();
        _refusedTimer.Start();
        PublishOverlays();
    }

    /// <summary>Sends the preview again with the outlines that lie over it.</summary>
    private void PublishOverlays()
    {
        _renderBackend.SetPreviewSurfaces(WithPlacementOutline(_lastPreviewGeometryVertices));
        RequestViewportRender();
    }
}
