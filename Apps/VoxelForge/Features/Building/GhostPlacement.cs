using System.Windows;
using System.Windows.Media.Media3D;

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
    private float[]? _ghostOutline;
    private Cell _ghostOrigin;

    private string _ghostStatus = "";

    private void SetGhost(VoxelClip clip, GhostKind kind)
    {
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
        // The ghost shows where it really goes: never partly outside the world.
        return WorldLimits.TryClampOrigin(origin, _ghostClip.SizeX, _ghostClip.SizeY, _ghostClip.SizeZ,
            WorldHeight, MaxHorizontalBlockCoordinate, out origin);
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
        float[] box = BuildSelectionOutlinePreviewVertices(origin, max);
        // Big clips show only the box; small ones also their merged outline, built once.
        _ghostOutline ??= BuildGhostOutline(clip);
        var vertices = new float[_ghostOutline.Length + box.Length];
        for (int i = 0; i < _ghostOutline.Length; i += 7)
        {
            _ghostOutline.AsSpan(i, 7).CopyTo(vertices.AsSpan(i));
            vertices[i] += origin.X;
            vertices[i + 1] += origin.Y;
            vertices[i + 2] += origin.Z;
        }
        box.CopyTo(vertices, _ghostOutline.Length);
        SetPreviewGeometry(vertices);
    }

    private float[] BuildGhostOutline(VoxelClip clip)
    {
        if (clip.BlockCount > MaximumOutlinedGhostCells || clip.MicroCount > 64 * MaximumOutlinedGhostCells) return [];
        var cells = new HashSet<Cell>(clip.Blocks().Select(block => block.Cell));
        foreach ((Cell cell, _) in clip.MicroVoxels())
        {
            cells.Add(new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4));
            if (cells.Count > MaximumOutlinedGhostCells) return [];
        }
        return BuildConnectedGroupOutlinePreviewVertices(cells, 0.06, default);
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

        Task<bool> job = RunEditJobAsync(kind == GhostKind.Move ? "Move" : "Place", world =>
        {
            var plan = new EditPlan();
            if (kind == GhostKind.Move) AddErase(plan, world, sourceMin, sourceMax);
            AddClip(plan, clip, origin, world.Token);
            LeaveOut(plan, skipped);
            return plan;
        });
        _selectionOperationTask = job;
        if (await job && kind == GhostKind.Move)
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
