using System.Windows;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

/// <summary>A clip that follows the pointer until it is placed: structure, paste or move.</summary>
public partial class MainWindow
{
    private const int MaximumOutlinedGhostCells = 4000;

    private enum GhostKind { Structure, Paste, Move }

    private VoxelClip? _ghostClip;
    private GhostKind _ghostKind;
    private (Cell Min, Cell Max) _moveSource;
    private long _moveRevision;
    private PreviewEdge[]? _ghostOutline;
    private Cell _ghostOrigin;

    private string _ghostStatus = "";

    private void SetGhost(VoxelClip clip, GhostKind kind)
    {
        // Only where it fits whole: the 3D Maker room is 16 wide.
        if (!WorldLimits.TryClampOrigin(default, clip.SizeX, clip.SizeY, clip.SizeZ, EditBounds, out _))
        {
            CancelGhost();
            ShowStatus("Too big");
            return;
        }
        SetPickArmed(false);
        _ghostClip = clip;
        _ghostKind = kind;
        _ghostOutline = null;
        ShowStatus(_ghostStatus = $"{clip.SizeX}\u00D7{clip.SizeY}\u00D7{clip.SizeZ}");
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void CancelGhost()
    {
        if (_ghostClip is null) return;
        _ghostClip = null;
        _ghostOutline = null;
        // Only the ghost's own status goes with it, not the result of placing.
        if (StatusToastText.Text == _ghostStatus)
        {
            _statusToastTimer.Stop();
            StatusToast.Visibility = Visibility.Collapsed;
        }
        _lastPreviewSignature = null;
        ClearPreviewGeometry();
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void CancelGhost_Click(object sender, RoutedEventArgs e) => CancelGhost();

    private bool TryGetGhostOrigin(Point point, out Cell origin)
    {
        origin = default;
        if (_ghostClip is null || GetHit(point) is not { } hit) return false;
        Cell normal = hit.IsFloor ? new Cell(0, 1, 0)
            : new Cell((int)Math.Round(hit.Normal.X), (int)Math.Round(hit.Normal.Y), (int)Math.Round(hit.Normal.Z));
        Cell target = hit.IsFloor ? hit.Cell : new Cell(hit.Cell.X + normal.X, hit.Cell.Y + normal.Y, hit.Cell.Z + normal.Z);
        origin = EditPlanning.PlacementOrigin(target, normal, _ghostClip.SizeX, _ghostClip.SizeY, _ghostClip.SizeZ);
        // The ghost shows where it really goes: never partly outside the world or the Maker room.
        return WorldLimits.TryClampOrigin(origin, _ghostClip.SizeX, _ghostClip.SizeY, _ghostClip.SizeZ,
            EditBounds, out origin);
    }

    private void UpdateGhostPreview(Point point)
    {
        if (_ghostClip is not VoxelClip clip) return;
        if (!TryGetGhostOrigin(point, out Cell origin))
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            CoordinatesLabel.Text = "";
            return;
        }

        List<Cell> skipped = ClipCellsAtPlayer(clip, origin);
        string signature = $"ghost:{origin.X},{origin.Y},{origin.Z}:{clip.GetHashCode()}:{string.Join(';', skipped)}";
        if (signature == _lastPreviewSignature) return;
        _lastPreviewSignature = signature;
        _ghostOrigin = origin;
        CoordinatesLabel.Text = $"X {origin.X}  Y {origin.Y}  Z {origin.Z}";
        if (skipped.Count > 0)
        {
            ShowGhostAroundPlayer(clip, origin, skipped);
            return;
        }

        var max = new Cell(origin.X + clip.SizeX - 1, origin.Y + clip.SizeY - 1, origin.Z + clip.SizeZ - 1);
        PreviewEdge[] box = BuildSelectionOutlinePreviewVertices(origin, max);
        // Big clips show only the box; small ones also their merged outline, built once.
        _ghostOutline ??= BuildGhostOutline(clip);
        SetPreviewGeometry([.. _ghostOutline.Select(edge => edge.Moved(origin.X, origin.Y, origin.Z)), .. box]);
    }

    private PreviewEdge[] BuildGhostOutline(VoxelClip clip)
    {
        if (clip.BlockCount > MaximumOutlinedGhostCells || clip.MicroCount > 64 * MaximumOutlinedGhostCells) return [];
        var cells = new HashSet<Cell>(clip.Blocks().Select(block => block.Cell));
        foreach ((Cell cell, _) in clip.MicroVoxels())
        {
            cells.Add(new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4));
            if (cells.Count > MaximumOutlinedGhostCells) return [];
        }
        return PreviewMesh.Outline(cells, PreviewLineColor(PreviewValidColor)).ToArray();
    }

    private async void PlaceGhost(Point point)
    {
        if (_ghostClip is not VoxelClip clip || _selectionOperationInProgress || _ghostTurning ||
            !TryGetGhostOrigin(point, out Cell origin))
            return;
        GhostKind kind = _ghostKind;
        (Cell sourceMin, Cell sourceMax) = _moveSource;
        if (kind == GhostKind.Move && _voxelRevision != _moveRevision)
        {
            ShowStatus("World changed");
            CancelGhost();
            return;
        }

        List<Cell> skipped = ClipCellsAtPlayer(clip, origin);
        // A move that left cells out would lose them: move nothing instead.
        if (kind == GhostKind.Move && skipped.Count > 0)
        {
            ShowStatus("Blocked");
            return;
        }

        Task<bool> job = RunEditJobAsync(kind == GhostKind.Move ? "Move" : "Place", _ =>
        {
            var plan = new EditPlan();
            if (kind == GhostKind.Move) plan.Erase.Add((sourceMin, sourceMax));
            plan.Clips.Add((clip, origin));
            plan.ClipSkips.UnionWith(skipped);
            return plan;
        });
        _selectionOperationTask = job;
        if (!await job) return;
        OutlineUntilDrawn(_swappedChunks);
        if (kind == GhostKind.Move)
        {
            if (_selectionA is not null)
            {
                _selectionA = origin;
                _selectionB = new Cell(origin.X + clip.SizeX - 1, origin.Y + clip.SizeY - 1, origin.Z + clip.SizeZ - 1);
            }
            CancelGhost();
            UpdateSelectionInfo();
            UpdateSelectionVisual();
        }
    }

    // The outline stays over the parts of a placed clip that are not drawn yet.
    private PreviewEdge[] _placementOutline = [];
    private readonly List<RenderChunkKey> _undrawn = [];
    private DispatcherTimer? _undrawnTimer;
    private DateTime _undrawnSince;

    private void OutlineUntilDrawn(IEnumerable<RenderChunkKey> chunks)
    {
        _undrawn.Clear();
        _undrawn.AddRange(chunks);
        _placementOutline = [];
        _undrawnSince = DateTime.UtcNow;
        _undrawnTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) => UpdatePlacementOutline(), Dispatcher);
        _undrawnTimer.Start();
        UpdatePlacementOutline();
    }

    private void UpdatePlacementOutline()
    {
        int before = _undrawn.Count;
        Point3D camera = GetBuildPriorityCameraPosition();
        int x = (int)Math.Floor(camera.X / RenderChunkSize), y = (int)Math.Floor(camera.Y / RenderChunkSize),
            z = (int)Math.Floor(camera.Z / RenderChunkSize);
        _undrawn.RemoveAll(key => !AwaitsRebuild(key) ||
            !IsChunkWithinRenderRange(key, x, y, z, HorizontalRenderDistanceChunks, VerticalRenderDistanceChunks));
        // A chunk that is culled may never be built.
        if ((DateTime.UtcNow - _undrawnSince).TotalSeconds > 4) _undrawn.Clear();
        if (_undrawn.Count == 0) _undrawnTimer!.Stop();
        else if (_undrawn.Count == before && _placementOutline.Length > 0) return;

        // One box around what is still missing; it shrinks as the nearest parts appear.
        _placementOutline = _undrawn.Count == 0 ? [] : BuildSelectionOutlinePreviewVertices(
            new Cell(_undrawn.Min(key => key.X) * RenderChunkSize, _undrawn.Min(key => key.Y) * RenderChunkSize,
                _undrawn.Min(key => key.Z) * RenderChunkSize),
            new Cell(_undrawn.Max(key => key.X) * RenderChunkSize + RenderChunkSize - 1,
                _undrawn.Max(key => key.Y) * RenderChunkSize + RenderChunkSize - 1,
                _undrawn.Max(key => key.Z) * RenderChunkSize + RenderChunkSize - 1));
        _renderBackend.SetPreviewSurfaces(WithPlacementOutline(_lastPreviewGeometryVertices));
        RequestViewportRender();
    }

    private float[] WithPlacementOutline(float[] preview)
    {
        if (_placementOutline.Length == 0 && _refusedOutline.Length == 0) return preview;
        float[] over = PreviewMesh.Build([.. _placementOutline, .. _refusedOutline], [], CurrentPreviewView());
        if (_isInteractive) over = PreviewNearFilter.Apply(over, _cameraEye.X, _cameraEye.Y, _cameraEye.Z, PreviewEyeClearance);
        return [.. preview, .. over];
    }

    partial void OnStructureTransformKey(bool flip, ref bool handled)
    {
        if (_ghostClip is null) return;
        handled = true;
        TransformGhost(clip => flip ? clip.FlipY(EditPlanning.OrientId) : clip.RotateY(1, EditPlanning.OrientId));
    }

    private bool _ghostTurning;

    private async void TransformGhost(Func<VoxelClip, VoxelClip> transform)
    {
        if (_ghostClip is not VoxelClip clip || _selectionOperationInProgress || _ghostTurning) return;
        _ghostTurning = true;
        VoxelClip turned;
        try { turned = await Task.Run(() => transform(clip)); }
        catch (OutOfMemoryException) { ShowStatus("Too big"); return; }
        finally { _ghostTurning = false; }
        if (!ReferenceEquals(_ghostClip, clip)) return;
        _ghostClip = turned;
        _ghostOutline = null;
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void RotateGhost_Click(object sender, RoutedEventArgs e) => RotatePlacement();

    private void FlipGhost_Click(object sender, RoutedEventArgs e) => FlipPlacement();

    private void MirrorGhostX_Click(object sender, RoutedEventArgs e) => TransformGhost(MirrorTransform(ClipMirrorAxis.X));

    private void MirrorGhostZ_Click(object sender, RoutedEventArgs e) => TransformGhost(MirrorTransform(ClipMirrorAxis.Z));
}
