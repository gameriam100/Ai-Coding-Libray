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
    private IEnumerable<Cell> GetBrushCells(Cell center) => EditRules.Brush(center, CurrentBrush());

    private void CaptureStrokeUndo()
    {
        if (_strokeUndoCaptured) return;
        PushUndo();
        _strokeUndoCaptured = true;
    }

    private bool ApplyPlaceCentersBatch(
        IReadOnlyList<Cell> centers,
        bool immediateBuild = true,
        bool captureUndo = true,
        Cell? refreshBoundsMin = null,
        Cell? refreshBoundsMax = null,
        BlockDefinition? selectedOverride = null,
        bool deferSideEffects = false,
        Action<IReadOnlyList<Cell>>? onApplied = null)
    {
        if (centers.Count == 0) return false;
        BlockDefinition selected = selectedOverride ?? PlacementBlock;
        bool customShape = selected.CustomShapeVoxels is { Length: 4096 };
        if (selected.CustomShapeVoxels is { Length: 4096 } shapeData &&
            !shapeData.Any(static occupied => occupied))
            return false;
        if (_isBuildingCustomBlock && customShape)
        {
            ShowStatus("No 3D blocks here");
            return false;
        }

        // A 3D block takes one cell per centre and cannot paint.
        HashSet<Cell> candidates = EditRules.Resolve(
            customShape ? centers : centers.SelectMany(GetBrushCells),
            !customShape && _brushMode == "Paint" ? EditKind.Paint : EditKind.Place,
            MaterialOf(selected), LiveWorld, PlayerBody()).Cells;

        if (candidates.Count == 0) return false;
        if (captureUndo) CaptureStrokeUndo();
        List<Cell> applied = SetVoxelsBatch(candidates.Select(cell =>
            new KeyValuePair<Cell, BlockDefinition>(cell, selected)));
        if (applied.Count == 0) return false;
        if (immediateBuild)
        {
            if (refreshBoundsMin is Cell min && refreshBoundsMax is Cell max)
                RefreshChunksForBounds(min, max, immediateBuild: true);
            else
                RefreshChunksForCells(applied, immediateBuild: true);
        }
        else if (!deferSideEffects)
        {
            foreach (Cell cell in applied) _pendingRenderCells.Add(cell);
        }

        if (!deferSideEffects)
        {
            EmitEditFeedback(applied, placing: true);
            ScheduleAutosave();
        }
        onApplied?.Invoke(applied);
        return true;
    }

    private bool ApplyPlaceAt(Cell center, bool rebuild = true, bool immediateBuild = true)
    {
        if (_isBuildingCustomBlock && PlacementBlock.CustomShapeVoxels is { Length: 4096 })
        {
            ShowStatus("No 3D blocks here");
            return false;
        }
        if (PlacementBlock.CustomShapeVoxels is { Length: 4096 } shape)
            return ApplyCustomShapeAt(center, shape);

        bool paint = _brushMode == "Paint";
        var cells = GetBrushCells(center).Where(InBounds).Distinct().ToList();
        var changes = cells.Where(cell => paint
                ? _voxels.TryGetValue(cell, out var existing) && existing.Id != PlacementBlock.Id
                : CanPlaceCell(cell))
            .ToList();
        if (changes.Count == 0) return false;
        CaptureStrokeUndo();
        var applied = SetVoxelsBatch(changes.Select(cell => new KeyValuePair<Cell, BlockDefinition>(cell, PlacementBlock)));
        if (applied.Count == 0) return false;
        if (rebuild) RefreshChunksForCells(applied, immediateBuild);
        else foreach (var cell in applied) _pendingRenderCells.Add(cell);
        EmitEditFeedback(applied, true);
        ScheduleAutosave();
        return true;
    }

    private bool ApplyBreakAt(Cell center, bool rebuild = true, bool immediateBuild = true)
    {
        var cells = EditRules.Resolve(GetBrushCells(center), EditKind.Break, default, LiveWorld, null).Cells.ToList();
        if (cells.Count == 0)
        {
            // A block-space parent maps to one 16³ microvoxel page. Ask storage
            // directly so a compressed page is materialized only for this bounded
            // page-level break operation rather than enumerating the whole region.
            var microCells = _smallVoxels.EnumerateBlockPage(center.X, center.Y, center.Z).ToList();
            if (microCells.Count == 0) return false;
            CaptureStrokeUndo();
            foreach (MicroCell micro in microCells) RemoveSmallVoxel(micro);
            RefreshChunksForMicroCells(microCells, immediateBuild);
            EmitEditFeedback([center], false);
            ScheduleAutosave();
            return true;
        }
        CaptureStrokeUndo();
        var brokenBlocks = cells.ToDictionary(cell => cell, cell => _voxels[cell]);
        var changed = RemoveVoxelsBatch(cells);
        if (changed.Count == 0) return false;
        if (rebuild) RefreshChunksForCells(changed, immediateBuild);
        else foreach (var cell in changed) _pendingRenderCells.Add(cell);
        EmitEditFeedback(changed, false, brokenBlocks: brokenBlocks);
        ScheduleAutosave();
        return true;
    }

    private bool ApplyCustomShapeAt(Cell parent, bool[] shape)
    {
        if (!shape.Any(occupied => occupied) || !CanPlaceCell(parent)) return false;
        if (_smallVoxels.ContainsBlockPage(parent.X, parent.Y, parent.Z))
        {
            ShowStatus("Space has small blocks");
            return false;
        }
        CaptureStrokeUndo();
        var applied = SetVoxelsBatch([new KeyValuePair<Cell, BlockDefinition>(parent, PlacementBlock)]);
        if (applied.Count == 0) return false;
        RefreshChunksForCells(applied, true);
        EmitEditFeedback(applied, true);
        ScheduleAutosave();
        return true;
    }

    private List<MicroCell> ExpandBlockToMicroCells(Cell parent)
    {
        if (!_voxels.TryGetValue(parent, out var block)) return new List<MicroCell>();
        RemoveVoxel(parent);
        var expanded = new List<MicroCell>(4096);
        int ox = parent.X * 16, oy = parent.Y * 16, oz = parent.Z * 16;
        for (int x = 0; x < 16; x++)
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
        {
            var micro = new MicroCell(ox + x, oy + y, oz + z);
            if (SetSmallVoxel(micro, block)) expanded.Add(micro);
        }
        return expanded;
    }

    private bool ApplySmallPlaceAt(MicroCell target)
    {
        if (!InMicroBounds(target)) return false;
        var parent = ToBlockCell(target);
        bool expandingLargeBlock = _voxels.ContainsKey(parent);
        bool alreadySelected = _smallVoxels.TryGetValue(target, out ushort existing) &&
            existing == _materials.GetId(PlacementBlock);
        if (!expandingLargeBlock && alreadySelected) return false;
        if (IsPlayerIntersectingMicroCell(target))
        {
            ShowStatus("Blocked");
            return false;
        }

        // Snapshot before converting a full-size voxel into 4,096 microvoxels so
        // a single undo restores the exact original large block.
        CaptureStrokeUndo();
        var touched = new List<MicroCell>();
        if (expandingLargeBlock) touched.AddRange(ExpandBlockToMicroCells(parent));
        bool placed = SetSmallVoxel(target, PlacementBlock);
        if (placed) touched.Add(target);
        if (touched.Count == 0) return false;
        RefreshChunksForMicroCells(touched);
        if (placed) EmitEditFeedback([parent], true);
        ScheduleAutosave();
        return true;
    }

    private bool ApplySmallBreakAt(MicroCell target)
    {
        if (!InMicroBounds(target)) return false;
        var parent = ToBlockCell(target);
        bool expandingLargeBlock = _voxels.ContainsKey(parent);
        if (!expandingLargeBlock && !_smallVoxels.ContainsKey(target)) return false;

        // Capture before expansion; otherwise undo would preserve the converted
        // microgrid instead of restoring the single large block.
        CaptureStrokeUndo();
        var expanded = expandingLargeBlock ? ExpandBlockToMicroCells(parent) : new List<MicroCell>();
        if (!_smallVoxels.TryGetValue(target, out ushort brokenMaterialId))
        {
            if (expanded.Count > 0)
            {
                RefreshChunksForMicroCells(expanded);
                ScheduleAutosave();
            }
            return expanded.Count > 0;
        }
        BlockDefinition brokenBlock = _materials.GetBlock(brokenMaterialId);
        RemoveSmallVoxel(target);
        expanded.Add(target);
        RefreshChunksForMicroCells(expanded);
        EmitEditFeedback([parent], false, brokenBlock: brokenBlock);
        ScheduleAutosave();
        return true;
    }

    private readonly record struct ConnectedComponentResult(
        HashSet<Cell> Cells,
        int MinX, int MinY, int MinZ,
        int MaxX, int MaxY, int MaxZ);

    private static ConnectedComponentResult ResolveConnectedComponent(
        RleVoxelWorld.Snapshot snapshot,
        Cell seed,
        string sourceBlockId,
        CancellationToken cancellationToken)
    {
        if (!snapshot.TryGetValue(seed, out BlockDefinition? first) ||
            first is null || first.Id != sourceBlockId)
            return new ConnectedComponentResult(new HashSet<Cell>(), 0, 0, 0, 0, 0, 0);

        int initialCapacity = Math.Min(snapshot.Count, 8192);
        var queue = new Queue<Cell>(Math.Max(1, initialCapacity));
        var visited = new HashSet<Cell>(Math.Max(1, initialCapacity)) { seed };
        int minX = seed.X, minY = seed.Y, minZ = seed.Z;
        int maxX = seed.X, maxY = seed.Y, maxZ = seed.Z;
        queue.Enqueue(seed);

        int processed = 0;
        while (queue.Count > 0)
        {
            if ((processed++ & 0x3FF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            Cell cell = queue.Dequeue();
            minX = Math.Min(minX, cell.X);
            minY = Math.Min(minY, cell.Y);
            minZ = Math.Min(minZ, cell.Z);
            maxX = Math.Max(maxX, cell.X);
            maxY = Math.Max(maxY, cell.Y);
            maxZ = Math.Max(maxZ, cell.Z);

            TryEnqueue(cell.X + 1, cell.Y, cell.Z);
            TryEnqueue(cell.X - 1, cell.Y, cell.Z);
            TryEnqueue(cell.X, cell.Y + 1, cell.Z);
            TryEnqueue(cell.X, cell.Y - 1, cell.Z);
            TryEnqueue(cell.X, cell.Y, cell.Z + 1);
            TryEnqueue(cell.X, cell.Y, cell.Z - 1);
        }

        return new ConnectedComponentResult(visited, minX, minY, minZ, maxX, maxY, maxZ);

        void TryEnqueue(int x, int y, int z)
        {
            var next = new Cell(x, y, z);
            if (visited.Contains(next) ||
                !snapshot.TryGetValue(next, out BlockDefinition? neighbor) ||
                neighbor is null || neighbor.Id != sourceBlockId)
                return;

            visited.Add(next);
            queue.Enqueue(next);
        }
    }

    private bool _connectedActionInProgress;
    private Task? _connectedActionTask;

    private Task ApplyConnectedGroup(Cell seed, bool breaking)
    {
        if (_connectedActionInProgress)
            return _connectedActionTask ?? Task.CompletedTask;
        if (!_voxels.TryGetValue(seed, out BlockDefinition? source) || source is null)
            return Task.CompletedTask;

        Task operation = ApplyConnectedGroupCoreAsync(seed, source, breaking);
        _connectedActionTask = operation;
        return operation;
    }

    private async Task ApplyConnectedGroupCoreAsync(Cell seed, BlockDefinition source, bool breaking)
    {
        _connectedActionInProgress = true;
        try
        {
            long revision = _voxelRevision;
            HashSet<Cell> result;
            if (_connectedPreviewRevision == revision &&
                _connectedPreviewSourceId == source.Id &&
                _connectedPreviewCells.Contains(seed))
            {
                // Reuse the exact complete component shown to the user.
                result = _connectedPreviewCells;
            }
            else
            {
                CancelConnectedPreviewRequest();
                RleVoxelWorld.Snapshot snapshot = _voxels.CaptureSnapshot();
                ShowStatus("Scanning…");
                ConnectedComponentResult component = await Task.Run(
                    () => ResolveConnectedComponent(snapshot, seed, source.Id, CancellationToken.None));
                result = component.Cells;
            }

            // Another edit may have changed the component while the worker was
            // resolving it. Never apply a stale snapshot to the live world.
            if (revision != _voxelRevision ||
                !_voxels.TryGetValue(seed, out BlockDefinition? currentSource) ||
                currentSource is null || currentSource.Id != source.Id)
            {
                ShowStatus("World changed");
                _lastPreviewSignature = null;
                UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
                return;
            }

            if (result.Count == 0) return;
            PushUndo();
            var changedCells = breaking
                ? RemoveVoxelsBatch(result)
                : SetVoxelsBatch(result
                    .Where(cell => !IsPlayerIntersecting(cell))
                    .Select(cell => new KeyValuePair<Cell, BlockDefinition>(cell, PlacementBlock)));
            if (changedCells.Count > 0)
            {
                RefreshChunksForCells(changedCells);
                EmitEditFeedback(changedCells, !breaking, brokenBlock: breaking ? source : null);
                ScheduleAutosave();
            }
            ShowStatus($"{(breaking ? "Broke" : "Replaced")} {changedCells.Count:N0}");
        }
        catch (Exception exception)
        {
            ShowStatus("Edit failed");
        }
        finally
        {
            _connectedActionInProgress = false;
        }
    }

    private void BreakCells(IEnumerable<Cell> cells)
    {
        var targets = cells.Distinct().Where(_voxels.ContainsKey).ToList();
        if (targets.Count == 0) return;
        if (!_strokeUndoCaptured) PushUndo();
        var brokenBlocks = targets.ToDictionary(cell => cell, cell => _voxels[cell]);
        var changed = RemoveVoxelsBatch(targets);
        if (changed.Count == 0) return;
        RefreshChunksForCells(changed);
        EmitEditFeedback(changed, false, brokenBlocks: brokenBlocks);
        ScheduleAutosave();
    }

    private bool _pickArmed;

    private void SetPickArmed(bool armed)
    {
        if (_pickArmed == armed) return;
        _pickArmed = armed;
        Ui.SetSelected(PickButton, armed);
    }

    private void PickButton_Click(object sender, RoutedEventArgs e)
    {
        SetPickArmed(!_pickArmed);
        if (_pickArmed) ShowStatus("Pick");
    }

    private void PickBlockAt(Point point)
    {
        var hit = GetHit(point);
        BlockDefinition? picked = null;
        if (hit?.SmallCell is { } micro && _smallVoxels.TryGetValue(micro, out ushort smallMaterialId))
            picked = _materials.GetBlock(smallMaterialId);
        else if (hit is not null && _voxels.TryGetValue(hit.Cell, out var block))
            picked = block;
        if (picked is null) return;
        PickBlock(picked);
        ShowStatus(picked.Name);
    }

}
