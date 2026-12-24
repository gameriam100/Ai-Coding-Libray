using System.Windows.Controls;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private long SelectionLimit()
    {
        double memoryGb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
        long ceiling = Math.Clamp((long)(memoryGb * 125_000), 32_768, 2_000_000);
        long estimate = Environment.ProcessorCount * 32_000L;
        return Math.Clamp(estimate, 32_768, ceiling);
    }

    private void ApplySelectionOperation(string action)
    {
        if (_selectionA is null || _selectionB is null) { ShowStatus("Pick both selection corners first."); return; }
        var a = _selectionA.Value; var b = _selectionB.Value;
        int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        int minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        double volume = (maxX - (double)minX + 1) * (maxY - minY + 1.0) * (maxZ - (double)minZ + 1);
        long limit = SelectionLimit();
        if (SelectedBlock.CustomShapeVoxels is { Length: 4096 } && action == "Fill") limit /= 8;
        if (volume > limit)
        {
            ShowStatus($"Selection is {volume:N0} blocks. The limit on this computer is {limit:N0}.");
            return;
        }
        PushUndo();
        var changedCells = new List<Cell>();
        MicroCell[] clearedMicroCells = Array.Empty<MicroCell>();
        if (action == "Clear")
        {
            clearedMicroCells = _smallVoxels.Keys
                .Where(cell =>
                {
                    Cell parent = ToBlockCell(cell);
                    return parent.X >= minX && parent.X <= maxX &&
                           parent.Y >= minY && parent.Y <= maxY &&
                           parent.Z >= minZ && parent.Z <= maxZ;
                })
                .ToArray();
            foreach (MicroCell cell in clearedMicroCells)
                RemoveSmallVoxel(cell);
        }
        if (action == "Fill" && SelectedBlock.CustomShapeVoxels is { Length: 4096 } customShape)
        {
            if (!customShape.Any(static occupied => occupied))
            {
                ShowStatus("The selected 3D block has no occupied voxels to fill.");
                return;
            }

            var fillCenters = new List<Cell>();
            for (int x = minX; x <= maxX; x++)
            for (int y = minY; y <= maxY; y++)
            for (int z = minZ; z <= maxZ; z++)
            {
                var cell = new Cell(x, y, z);
                if (InBounds(cell)) fillCenters.Add(cell);
            }

            bool placed = ApplyPlaceCentersBatch(fillCenters, captureUndo: false);
            UpdateSelectionInfo();
            UpdateSelectionVisual();
            UpdateStats();
            if (!placed)
                ShowStatus("No valid cells in the selected area for this 3D block.");
            else
                ShowStatus($"Filled selection with {fillCenters.Count:N0} custom 3D block position(s).");
            return;
        }
        else if (action is "Fill" or "Clear")
        {
            for (int x = minX; x <= maxX; x++)
            for (int z = minZ; z <= maxZ; z++)
            {
                var columnChanges = action == "Fill"
                    ? SetVerticalVoxelSpan(x, z, minY, maxY - minY + 1, SelectedBlock)
                    : RemoveVerticalVoxelSpan(x, z, minY, maxY - minY + 1);
                changedCells.AddRange(columnChanges);
            }
        }
        else
        {
            for (int x = minX; x <= maxX; x++)
            for (int y = minY; y <= maxY; y++)
            for (int z = minZ; z <= maxZ; z++)
            {
                bool ex = x == minX || x == maxX;
                bool ey = y == minY || y == maxY;
                bool ez = z == minZ || z == maxZ;
                bool shell = ex || ey || ez;
                bool edge = (ex && ey) || (ex && ez) || (ey && ez);
                bool checker = ((x - minX) + (y - minY) + (z - minZ)) % 2 == 0;
                var cell = new Cell(x, y, z);
                bool occupied = _voxels.ContainsKey(cell);
                bool write = action switch
                {
                    "Replace" => occupied,
                    "Hollow" => shell,
                    "Walls" => ex || ez,
                    "Ceiling" => y == maxY,
                    "Frame" => edge,
                    "Pillars" => ex && ez,
                    "Checkerboard" => checker,
                    _ => false
                };
                if (!write || (action == "Replace" && !occupied)) continue;
                if (SetVoxelChanged(cell, SelectedBlock)) changedCells.Add(cell);
            }
        }
        RefreshChunksForCells(changedCells);
        if (clearedMicroCells.Length > 0)
            RefreshChunksForMicroCells(clearedMicroCells);
        ScheduleAutosave();
        ShowStatus($"Applied {action.ToLowerInvariant()} to selection.");
    }
}
