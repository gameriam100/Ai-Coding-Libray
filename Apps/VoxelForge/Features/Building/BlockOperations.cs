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
    private IEnumerable<Cell> GetBrushCells(Cell center)
    {
        int size = Math.Clamp(_brushSize, 1, 16);
        int start = -(size - 1) / 2;
        int end = start + size - 1;
        bool drawing = _brushMode == "Drawing";
        string axis = drawing ? (_drawingAxis ?? (_drawingPlane == "Floor" ? "y" : "z")) : "";
        for (int x = start; x <= end; x++)
        for (int y = start; y <= end; y++)
        for (int z = start; z <= end; z++)
        {
            if (drawing)
            {
                if (axis == "y" && y != 0) continue;
                if (axis == "x" && x != 0) continue;
                if (axis == "z" && z != 0) continue;
            }
            if (!IsInsideBrush(x, y, z, size, _brushShape, drawing, axis)) continue;
            int px = center.X + x, py = center.Y + y, pz = center.Z + z;
            yield return new Cell(px, py, pz);
            if (_mirrorX)
            {
                if (drawing && axis == "y") yield return new Cell(center.X - x, py, pz);
                else if (drawing && axis == "x") yield return new Cell(px, py, center.Z - z);
                else if (drawing && axis == "z") yield return new Cell(center.X - x, py, pz);
                else if (!drawing) yield return new Cell(center.X - x, py, pz);
            }
            if (_mirrorY)
            {
                if (drawing && axis == "y") yield return new Cell(px, py, center.Z - z);
                else if (drawing && axis == "x") yield return new Cell(px, center.Y - y, pz);
                else if (drawing && axis == "z") yield return new Cell(px, center.Y - y, pz);
                else if (!drawing) yield return new Cell(px, center.Y - y, pz);
            }
            if (_mirrorX && _mirrorY)
            {
                if (drawing && axis == "y") yield return new Cell(center.X - x, py, center.Z - z);
                else if (drawing && axis == "x") yield return new Cell(px, center.Y - y, center.Z - z);
                else if (drawing && axis == "z") yield return new Cell(center.X - x, center.Y - y, pz);
                else if (!drawing) yield return new Cell(center.X - x, center.Y - y, pz);
            }
        }
    }

    private static bool IsInsideBrush(int x, int y, int z, int size, string shape, bool drawing, string axis)
    {
        if (shape == "Cube" || size == 1) return true;
        double radius = Math.Max(0.5, size / 2.0);
        double nx = (x + 0.5) / radius;
        double ny = (y + 0.5) / radius;
        double nz = (z + 0.5) / radius;
        if (drawing)
        {
            if (axis == "y") return shape switch
            {
                "Sphere" => nx * nx + nz * nz <= 1.3,
                "Cylinder" => nx * nx + nz * nz <= 1.2,
                "Pyramid" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Plane" => true,
                "Cone" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Diamond" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Hollow cube" => Math.Abs(x) == (size - 1) / 2 || Math.Abs(z) == (size - 1) / 2,
                "Ring" => nx * nx + nz * nz <= 1.4 && nx * nx + nz * nz >= 0.35,
                "Dome" => nx * nx + nz * nz <= 1.3,
                _ => true
            };
            if (axis == "x") return Math.Abs(y) + Math.Abs(z) <= size / 2.0;
            if (axis == "z") return Math.Abs(x) + Math.Abs(y) <= size / 2.0;
        }
        return shape switch
        {
            "Sphere" => nx * nx + ny * ny + nz * nz <= 1.3,
            "Cylinder" => nx * nx + nz * nz <= 1.2,
            "Pyramid" => Math.Abs(x) + Math.Abs(z) <= (size - 1) / 2.0 + (size - 1 - Math.Abs(y)) / 2.0,
            "Plane" => y == 0,
            "Cone" => Math.Abs(x) + Math.Abs(z) <= Math.Max(0, (size - 1 - y) / 2.0),
            "Diamond" => Math.Abs(x) + Math.Abs(y) + Math.Abs(z) <= size / 2.0,
            "Hollow cube" => Math.Abs(x) == (size - 1) / 2 || Math.Abs(y) == (size - 1) / 2 || Math.Abs(z) == (size - 1) / 2,
            "Ring" => nx * nx + nz * nz <= 1.4 && nx * nx + nz * nz >= 0.35,
            "Dome" => nx * nx + nz * nz + ny * ny <= 1.3 && y >= 0,
            _ => true
        };
    }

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
        BlockDefinition selected = selectedOverride ?? SelectedBlock;
        bool customShape = selected.CustomShapeVoxels is { Length: 4096 };
        if (selected.CustomShapeVoxels is { Length: 4096 } shapeData &&
            !shapeData.Any(static occupied => occupied))
            return false;
        if (_isBuildingCustomBlock && customShape)
        {
            ShowStatus("Custom 3D blocks cannot be placed inside the 3D Block Maker.");
            return false;
        }

        var candidates = new HashSet<Cell>();
        if (customShape)
        {
            for (int i = 0; i < centers.Count; i++)
            {
                Cell parent = centers[i];
                if (!CanPlaceCell(parent)) continue;
                if (_smallVoxels.ContainsBlockPage(parent.X, parent.Y, parent.Z)) continue;
                candidates.Add(parent);
            }
        }
        else
        {
            bool paint = _brushMode == "Paint";
            foreach (Cell center in centers)
            foreach (Cell cell in GetBrushCells(center))
            {
                if (!InBounds(cell)) continue;
                if (paint)
                {
                    if (_voxels.TryGetValue(cell, out BlockDefinition? existing) &&
                        existing.Id != selected.Id)
                        candidates.Add(cell);
                }
                else if (CanPlaceCell(cell))
                {
                    candidates.Add(cell);
                }
            }
        }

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
        if (_isBuildingCustomBlock && SelectedBlock.CustomShapeVoxels is { Length: 4096 })
        {
            ShowStatus("Custom 3D blocks cannot be placed inside the 3D Block Maker.");
            return false;
        }
        if (SelectedBlock.CustomShapeVoxels is { Length: 4096 } shape)
            return ApplyCustomShapeAt(center, shape);

        bool paint = _brushMode == "Paint";
        var cells = GetBrushCells(center).Where(InBounds).Distinct().ToList();
        var changes = cells.Where(cell => paint
                ? _voxels.TryGetValue(cell, out var existing) && existing.Id != SelectedBlock.Id
                : CanPlaceCell(cell))
            .ToList();
        if (changes.Count == 0) return false;
        CaptureStrokeUndo();
        var applied = SetVoxelsBatch(changes.Select(cell => new KeyValuePair<Cell, BlockDefinition>(cell, SelectedBlock)));
        if (applied.Count == 0) return false;
        if (rebuild) RefreshChunksForCells(applied, immediateBuild);
        else foreach (var cell in applied) _pendingRenderCells.Add(cell);
        EmitEditFeedback(applied, true);
        ScheduleAutosave();
        return true;
    }

    private bool ApplyBreakAt(Cell center, bool rebuild = true, bool immediateBuild = true)
    {
        var cells = GetBrushCells(center).Where(InBounds).Distinct().Where(_voxels.ContainsKey).ToList();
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
            ShowStatus("That block space already contains small blocks.");
            return false;
        }
        CaptureStrokeUndo();
        var applied = SetVoxelsBatch([new KeyValuePair<Cell, BlockDefinition>(parent, SelectedBlock)]);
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
            existing == _materials.GetId(SelectedBlock);
        if (!expandingLargeBlock && alreadySelected) return false;
        if (IsPlayerIntersectingMicroCell(target))
        {
            ShowStatus("Cannot place a small block inside the player.");
            return false;
        }

        // Snapshot before converting a full-size voxel into 4,096 microvoxels so
        // a single undo restores the exact original large block.
        CaptureStrokeUndo();
        var touched = new List<MicroCell>();
        if (expandingLargeBlock) touched.AddRange(ExpandBlockToMicroCells(parent));
        bool placed = SetSmallVoxel(target, SelectedBlock);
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
                ShowStatus("Resolving connected block group…");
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
                ShowStatus("World changed while resolving the connected group. Click again to retry.");
                _lastPreviewSignature = null;
                UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
                return;
            }

            if (result.Count == 0) return;
            WorldEditHistorySnapshot undoSnapshot = CaptureWorldEditHistorySnapshot();
            var changedCells = breaking
                ? RemoveVoxelsBatch(result)
                : SetVoxelsBatch(result
                    .Where(cell => !IsPlayerIntersecting(cell))
                    .Select(cell => new KeyValuePair<Cell, BlockDefinition>(cell, SelectedBlock)));
            if (changedCells.Count > 0)
            {
                _editHistory.PushUndo(undoSnapshot);
                RefreshChunksForCells(changedCells);
                EmitEditFeedback(changedCells, !breaking, brokenBlock: breaking ? source : null);
                ScheduleAutosave();
            }
            ShowStatus(changedCells.Count == 0
                ? "The connected group produced no world changes."
                : breaking
                    ? $"Broke {changedCells.Count:N0} connected blocks."
                    : $"Replaced {changedCells.Count:N0} connected blocks.");
        }
        catch (Exception exception)
        {
            ShowStatus($"Connected block operation failed: {exception.Message}");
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

    private void PickBlockAt(Point point)
    {
        var hit = GetHit(point);
        if (hit?.SmallCell is { } micro && _smallVoxels.TryGetValue(micro, out ushort smallMaterialId))
        {
            SelectBlock(_materials.GetBlock(smallMaterialId).Id);
            return;
        }
        if (hit is not null && _voxels.TryGetValue(hit.Cell, out var block)) SelectBlock(block.Id);
    }

}
