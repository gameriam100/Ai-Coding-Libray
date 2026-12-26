using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

/// <summary>
/// The link between the editor and <see cref="EditRules"/>, and the one place that
/// refreshes the preview: a change only marks it dirty, and it is rebuilt once per frame.
/// </summary>
public partial class MainWindow
{
    private const double PreviewFlushMilliseconds = 8;
    private const double StrokeFlushMilliseconds = 33;
    private const double PreviewEyeClearance = 0.3;
    private static readonly Color PreviewRefusedColor = Color.FromRgb(214, 40, 40);

    private bool _previewDirty;
    private bool _previewFlushQueued;
    private bool _previewPointerAway;
    private long _previewFlushStamp;
    private long _previewWorldRevision = -1;
    private DispatcherTimer? _previewTimer;
    private PreviewEdge[] _previewEdges = [];
    private PreviewQuad[] _previewFaces = [];
    private float[] _previewBuilt = Array.Empty<float>();
    private PreviewView _previewBuiltView;
    private bool _previewSourceChanged;
    /// <summary>The block face under the aim, to frame it when it fills the screen.</summary>
    private AimFace? _previewAim;
    private AimFace? _previewBuiltAim;
    /// <summary>The blocks the shown preview will change.</summary>
    private HashSet<Cell> _previewCells = new();
    private HashSet<MicroCell> _previewMicroCells = new();

    private readonly record struct AimFace(Cell Cell, int Axis, int Sign, double X, double Y, double Z);

    private sealed class EditWorld(MainWindow window) : IEditWorld
    {
        public bool InBounds(Cell cell) => window.InBounds(cell);
        public bool IsSolid(Cell cell) => window._collisionOccupancy.IsOccupied(cell);
        public string? BlockId(Cell cell) =>
            window._voxels.TryGetValue(cell, out BlockDefinition? block) ? block.Id : null;
        public bool HasSmallBlocks(Cell cell) => window._smallVoxels.ContainsBlockPage(cell.X, cell.Y, cell.Z);
    }

    private EditWorld? _editWorld;
    private EditWorld LiveWorld => _editWorld ??= new EditWorld(this);

    /// <summary>The player's space, or null when there is no body: orbit view and no-clip.</summary>
    private PlayerVolume? PlayerBody() => _isInteractive && !_noClip
        ? PlayerVolume.At(_cameraEye.X, _cameraEye.Y, _cameraEye.Z, PlayerWidth, PlayerHeight, PlayerEyeHeight)
        : null;

    private BrushSpec CurrentBrush() => new(_brushSize, _brushShape, _brushMode == "Drawing",
        _drawingAxis ?? (_drawingPlane == "Floor" ? "y" : "z"), _mirrorX, _mirrorY);

    private EditKind PlaceKind => _brushMode == "Paint" ? EditKind.Paint : EditKind.Place;

    private static EditMaterial MaterialOf(BlockDefinition block) =>
        new(block.Id, block.CustomShapeVoxels is { Length: 4096 });

    private bool CanBeBuilt(BlockDefinition block) =>
        block.CustomShapeVoxels is not { Length: 4096 } shape ||
        !_isBuildingCustomBlock && shape.AsSpan().Contains(true);

    private double CurrentReach() => BuildViewModeRules.Reach(_buildViewMode, _infiniteRange || _twoDMode,
        _blockRange, GetEditorRayTraceReachBlocks());

    private bool TargetWithinReach(Cell cell, Point pointer) => GetRay(pointer) is { } ray &&
        EditRules.WithinReach(cell, ray.Origin.X, ray.Origin.Y, ray.Origin.Z, CurrentReach());

    /// <summary>The blocks that placing or painting the selected block at these cells changes.</summary>
    private EditResult ResolvePlacement(IEnumerable<Cell> candidates)
    {
        BlockDefinition block = PlacementBlock;
        return CanBeBuilt(block)
            ? EditRules.Resolve(candidates, PlaceKind, MaterialOf(block), LiveWorld, PlayerBody())
            : new EditResult(new HashSet<Cell>(), EditRefusal.None);
    }

    private IEnumerable<Cell> PlacementCandidates(Cell center) =>
        EditRules.Candidates(center, PlaceKind, MaterialOf(PlacementBlock), CurrentBrush());

    /// <summary>What releasing the held button does now: the stroke preview and the commit both use it.</summary>
    private EditResult ResolveStrokeEdit()
    {
        if (_strokeIsPlacement) return ResolvePlacement(_strokePreviewCells);
        EditResult result = EditRules.Resolve(_strokePreviewCells, EditKind.Break, default, LiveWorld, null);
        BrushSpec brush = CurrentBrush();
        foreach (Cell center in _strokeCenterCells)
            if (EditRules.BreaksSmallBlocks(center, brush, LiveWorld)) result.Cells.Add(center);
        return result;
    }

    /// <summary>What a right click at this hit would build.</summary>
    private HashSet<Cell> ResolveClick(Point point, HitInfo hit)
    {
        // A click in drawing mode first picks its plane; look through the same plane.
        var plane = (_drawingAxis, _drawingPlaneCoordinate, _drawingMinY);
        bool pickPlane = _brushMode == "Drawing" && _drawingAxis is null;
        if (pickPlane) StartDrawingPlane(hit, point);
        HashSet<Cell> cells = ResolvePlaceTarget(point, hit) is Cell target
            ? ResolvePlacement(PlacementCandidates(target)).Cells
            : [];
        if (pickPlane) (_drawingAxis, _drawingPlaneCoordinate, _drawingMinY) = plane;
        return cells;
    }

    private bool CanPlaceMicro(MicroCell target)
    {
        if (!InMicroBounds(target) || IsPlayerIntersectingMicroCell(target)) return false;
        // Placing only fills what is empty. A ray through an exact edge can name a cell inside the wall.
        if (_brushMode != "Paint") return !IsCanonicalMicrocellOccupied(target, ToBlockCell(target));
        // Painting into a full block turns it into small blocks first, so that always changes it.
        return _voxels.ContainsKey(ToBlockCell(target)) || !_smallVoxels.TryGetValue(target, out ushort existing) ||
            existing != _materials.GetId(PlacementBlock);
    }

    private void InvalidatePreview()
    {
        _previewDirty = true;
        QueuePreviewFlush();
    }

    private void QueuePreviewFlush()
    {
        if (_previewFlushQueued || Dispatcher.HasShutdownStarted) return;
        _previewFlushQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _previewFlushQueued = false;
            FlushPreview();
        }));
    }

    /// <summary>
    /// Rebuilds a dirty preview. Also called before a frame is published, so that walking
    /// keeps the preview in step; a flush that comes too early runs again shortly.
    /// </summary>
    private void FlushPreview()
    {
        if (_voxelRevision != _previewWorldRevision) _previewDirty = true;
        if (!_previewDirty || !_editorStateInitialized) return;

        bool stroking = _strokeActive || _smallBlocksMode && _rightDragging;
        double wait = (stroking ? StrokeFlushMilliseconds : PreviewFlushMilliseconds) -
            System.Diagnostics.Stopwatch.GetElapsedTime(_previewFlushStamp).TotalMilliseconds;
        if (_previewFlushStamp != 0 && wait > 0)
        {
            if (_previewTimer is null)
            {
                _previewTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher);
                _previewTimer.Tick += (_, _) =>
                {
                    _previewTimer.Stop();
                    FlushPreview();
                };
            }
            if (!_previewTimer.IsEnabled)
            {
                _previewTimer.Interval = TimeSpan.FromMilliseconds(wait);
                _previewTimer.Start();
            }
            return;
        }

        _previewDirty = false;
        _previewFlushStamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _previewWorldRevision = _voxelRevision;
        if (_previewPointerAway && !_isInteractive)
        {
            ClearPreviewGeometry();
            return;
        }
        Point point = _isInteractive && !_interactiveMenuOpen ? RendererViewportCenter : _lastPreviewPoint;
        RunBuildAction("Preview", () =>
        {
            RebuildPreview(point);
            _previewAim = AimFaceAt(point);
        });
        // The eye may have moved while the preview stayed the same.
        PublishPreviewGeometry();
    }

    private AimFace? AimFaceAt(Point point)
    {
        if (_smallBlocksMode || _ghostClip is not null || IsSelectionToolActive() || _activeTab == "attributes" ||
            _brushMode == "Drawing" && _drawingAxis is not null ||
            GetHit(point) is not { IsFloor: false } hit || !_voxels.TryGetValue(hit.Cell, out BlockDefinition? block) ||
            block.CustomShapeVoxels is not null)
            return null;
        Vector3D normal = ResolveHitFaceNormal(hit, GetRay(point)?.Direction ?? hit.Normal);
        int axis = DominantAxis(normal);
        return new AimFace(hit.Cell, axis, VectorAxisValue(normal, axis) < 0 ? -1 : 1, hit.Point.X, hit.Point.Y, hit.Point.Z);
    }

    /// <summary>
    /// Draws the cells of an edit with one outline around them, the block itself see-through
    /// where one is placed, and thinner the block that is aimed at.
    /// </summary>
    private void ShowEditPreview(HashSet<Cell> cells, Cell? aimed, bool placingBlock)
    {
        bool ghost = placingBlock && _brushMode != "Paint";
        string signature = $"edit|{PlacementBlock.Id}|{ghost}|{aimed}|{_previewWorldRevision}|{_glAtlasRevision}";
        if (signature == _lastPreviewSignature && _previewCells.SetEquals(cells)) return;
        _lastPreviewSignature = signature;
        _previewCells = new HashSet<Cell>(cells);
        _previewMicroCells.Clear();

        PreviewColor line = PreviewLineColor(PreviewValidColor);
        List<PreviewEdge> edges = PreviewMesh.Outline(cells, line);
        if (aimed is Cell aim && !cells.Contains(aim))
            edges.AddRange(PreviewMesh.Outline(new HashSet<Cell> { aim }, line, scale: 0.5f));
        SetPreviewGeometry(edges.ToArray(), ghost ? BlockGhost(cells) : null);
    }

    private const float GhostAlpha = 0.62f;

    private static float GhostShade(int face) => face switch { 0 => 1f, 1 => 0.55f, 2 or 3 => 0.7f, _ => 0.85f };

    /// <summary>The placed block as it will look (shape, texture, orientation), see-through.</summary>
    private PreviewQuad[] BlockGhost(IReadOnlySet<Cell> cells)
    {
        if (cells.Count == 0) return [];
        BlockDefinition block = PlacementBlock;
        BakedBlockShape shape = block.CustomShapeVoxels is { Length: 4096 } voxels
            ? BakedBlockShape.For(voxels, block.CustomShapeMaterials, block.CustomShapeColorIds)
            : BakedBlockShape.Cube;
        byte[]?[] tiles = new[] { block.TopTexture, block.BottomTexture, block.SideTexture }
            .Select(texture => texture is null ? null : TilePixels(texture)).ToArray();
        Color[]? materialColors = shape.Materials?
            .Select(id => _blocks.FirstOrDefault(item => item.Id == id)?.Color ?? Colors.White).ToArray();

        PreviewColor Pixel(int face, int material, int u, int v)
        {
            float shade = GhostShade(face);
            byte[]? tile = tiles[face switch { 0 => 0, 1 => 1, _ => 2 }];
            if (materialColors is not null && material < materialColors.Length || tile is null)
            {
                Color flat = materialColors is not null && material < materialColors.Length
                    ? materialColors[material] : block.Color;
                return new PreviewColor(flat.R / 255f * shade, flat.G / 255f * shade, flat.B / 255f * shade, GhostAlpha);
            }
            int p = ((15 - v) * 16 + u) * 4;
            return new PreviewColor(tile[p + 2] / 255f * shade, tile[p + 1] / 255f * shade, tile[p] / 255f * shade,
                GhostAlpha * tile[p + 3] / 255f);
        }

        var averages = new Dictionary<(int Face, int Material), PreviewColor>();
        PreviewColor Average(int face, int material)
        {
            if (averages.TryGetValue((face, material), out PreviewColor color)) return color;
            float r = 0, g = 0, b = 0, a = 0;
            for (int v = 0; v < 16; v++)
            for (int u = 0; u < 16; u++)
            {
                PreviewColor pixel = Pixel(face, material, u, v);
                r += pixel.R; g += pixel.G; b += pixel.B; a += pixel.A;
            }
            return averages[(face, material)] = new PreviewColor(r / 256, g / 256, b / 256, a / 256);
        }

        return PreviewGhost.Faces(cells, shape, Pixel, Average).ToArray();
    }

    private void ShowMicroPreview(HashSet<MicroCell> cells)
    {
        const int MaximumFilled = 512;
        _previewCells.Clear();
        _previewMicroCells = cells;
        var units = new HashSet<Cell>(cells.Select(cell => new Cell(cell.X, cell.Y, cell.Z)));
        PreviewEdge[] edges = PreviewMesh.Outline(units, PreviewLineColor(PreviewValidColor), size: 1f / 16f).ToArray();
        PreviewQuad[] faces = [];
        if (_brushMode != "Paint" && units.Count <= MaximumFilled)
        {
            Color fill = PlacementBlock.Color;
            PreviewColor Fill(int face, int material)
            {
                float shade = GhostShade(face);
                return new PreviewColor(fill.R / 255f * shade, fill.G / 255f * shade, fill.B / 255f * shade, GhostAlpha);
            }
            faces = PreviewGhost.Faces(units, BakedBlockShape.Cube, (face, material, _, _) => Fill(face, material),
                Fill, size: 1f / 16f, flat: true).ToArray();
        }
        SetPreviewGeometry(edges, faces);
    }

    /// <summary>The cells of the player that a clip at this origin would write.</summary>
    private List<Cell> ClipCellsAtPlayer(VoxelClip clip, Cell origin) =>
        PlayerBody() is not PlayerVolume body ? [] : body.Cells()
            .Where(cell => InBounds(cell) && clip.HasContent(cell.X - origin.X, cell.Y - origin.Y, cell.Z - origin.Z))
            .ToList();

    /// <summary>A ghost around the player: without the player's cells, red where one is left out.</summary>
    private void ShowGhostAroundPlayer(VoxelClip clip, Cell origin, List<Cell> skipped)
    {
        var cells = new HashSet<Cell>();
        if (clip.BlockCount <= MaximumOutlinedGhostCells)
            foreach ((Cell cell, _) in clip.Blocks(origin))
                if (InBounds(cell)) cells.Add(cell);
        cells.ExceptWith(skipped);
        var eye = new Cell((int)Math.Floor(_cameraEye.X), (int)Math.Floor(_cameraEye.Y), (int)Math.Floor(_cameraEye.Z));
        var max = new Cell(origin.X + clip.SizeX - 1, origin.Y + clip.SizeY - 1, origin.Z + clip.SizeZ - 1);
        SetPreviewGeometry(
        [
            .. PreviewMesh.Outline(cells, PreviewLineColor(PreviewValidColor)),
            .. PreviewMesh.Outline(skipped.Where(cell => cell != eye).ToHashSet(), PreviewLineColor(PreviewRefusedColor)),
            .. BuildSelectionOutlinePreviewVertices(origin, max)
        ]);
    }

    /// <summary>Takes what would be written into the player's cells out of a plan.</summary>
    private static void LeaveOut(EditPlan plan, List<Cell> skipped)
    {
        if (skipped.Count == 0) return;
        var cells = skipped.ToHashSet();
        plan.Blocks.RemoveAll(edit => cells.Contains(edit.Cell));
        plan.ClearMicro.RemoveAll(box => box.Min == box.Max && cells.Contains(box.Min));
        plan.Micro.RemoveAll(micro => cells.Contains(new Cell(micro.Cell.X >> 4, micro.Cell.Y >> 4, micro.Cell.Z >> 4)));
        foreach (Cell cell in cells)
        {
            plan.Lights.Remove(cell);
            plan.LightsKnown.Remove(cell);
        }
    }
}
