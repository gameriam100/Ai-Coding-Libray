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
    private void BeginSelectionHandleDrag(SelectionHandleHit hit, Point point)
    {
        if (_selectionA is null || _selectionB is null) return;
        var a = _selectionA.Value;
        var b = _selectionB.Value;
        Point3D center = new((Math.Min(a.X, b.X) + Math.Max(a.X, b.X) + 1) / 2.0,
            (Math.Min(a.Y, b.Y) + Math.Max(a.Y, b.Y) + 1) / 2.0,
            (Math.Min(a.Z, b.Z) + Math.Max(a.Z, b.Z) + 1) / 2.0);
        Point? centerScreen = ProjectWorldPoint(center);
        Point? xScreen = ProjectWorldPoint(center + new Vector3D(1, 0, 0));
        Point? zScreen = ProjectWorldPoint(center + new Vector3D(0, 0, 1));
        Vector sx = centerScreen is not null && xScreen is not null ? xScreen.Value - centerScreen.Value : new Vector(48, 0);
        Vector sz = centerScreen is not null && zScreen is not null ? zScreen.Value - centerScreen.Value : new Vector(0, 48);
        if (sx.LengthSquared < 0.1) sx = new Vector(48, 0);
        if (sz.LengthSquared < 0.1) sz = new Vector(0, 48);
        double determinant = sx.X * sz.Y - sz.X * sx.Y;
        // Looking near level squashes the ground plane; steer by camera heading instead.
        if (sx.Length < 16 || sz.Length < 16 || Math.Abs(determinant) < 0.35 * sx.Length * sz.Length)
        {
            double pixels = Math.Clamp(1.0 / GetWorldUnitsPerScreenPixel(center), 16.0, 120.0);
            sx = new Vector(Math.Cos(_yaw), Math.Sin(_yaw)) * pixels;
            sz = new Vector(-Math.Sin(_yaw), Math.Cos(_yaw)) * pixels;
            determinant = sx.X * sz.Y - sz.X * sx.Y;
        }
        _selectionDrag = new SelectionDragState
        {
            Kind = hit.Kind,
            Axis = hit.Axis,
            Side = hit.Side,
            StartA = a,
            StartB = b,
            StartPoint = point,
            ScreenAxis = hit.ScreenAxis,
            AxisLengthSquared = hit.AxisLengthSquared,
            ScreenXAxis = sx,
            ScreenZAxis = sz,
            ScreenBasisDeterminant = Math.Abs(determinant) < 0.001 ? 0 : determinant
        };
        _selectionDragTotal = new Vector();
        if (_isInteractive)
        {
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
        }
        FocusViewportForPointerInput();
    }

    private void ApplySelectionHandleDragDelta(Vector delta)
    {
        if (_selectionDrag is null) return;
        _selectionDragTotal += delta;
        UpdateSelectionHandleDrag(_selectionDragTotal);
    }

    private void EndSelectionHandleDrag()
    {
        if (_selectionDrag is null) return;
        _selectionDrag = null;
        _selectionDragTotal = new Vector();
        UpdateSelectionVisual();
        ScheduleAutosave();
    }

    private void UpdateSelectionHandleDrag(Vector mouseDelta)
    {
        if (_selectionDrag is not { } drag) return;
        Cell a = drag.StartA;
        Cell b = drag.StartB;
        if (drag.Kind == "resize")
        {
            int av = GetCellAxis(a, drag.Axis), bv = GetCellAxis(b, drag.Axis);
            bool editA = drag.Side > 0 ? av >= bv : av <= bv;
            int startCoord = editA ? av : bv;
            int otherCoord = editA ? bv : av;
            int steps = (int)Math.Round(Dot2D(mouseDelta, drag.ScreenAxis) / drag.AxisLengthSquared);
            int next = drag.Axis == "y"
                ? Math.Clamp(startCoord + steps, 0, WorldHeight - 1)
                : (int)Math.Clamp((long)startCoord + steps, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);
            next = drag.Side > 0 ? Math.Max(otherCoord, next) : Math.Min(otherCoord, next);
            if (editA) a = WithCellAxis(a, drag.Axis, next); else b = WithCellAxis(b, drag.Axis, next);
        }
        else if (drag.Kind == "move-axis")
        {
            int av = GetCellAxis(a, drag.Axis), bv = GetCellAxis(b, drag.Axis);
            int min = Math.Min(av, bv), max = Math.Max(av, bv);
            int steps = (int)Math.Round(Dot2D(mouseDelta, drag.ScreenAxis) / drag.AxisLengthSquared);
            steps = drag.Axis == "y"
                ? Math.Clamp(steps, -min, WorldHeight - 1 - max)
                : (int)Math.Clamp((long)steps, -MaxHorizontalBlockCoordinate - (long)min, MaxHorizontalBlockCoordinate - (long)max);
            a = WithCellAxis(a, drag.Axis, av + steps);
            b = WithCellAxis(b, drag.Axis, bv + steps);
        }
        else if (drag.Kind == "move" && drag.ScreenBasisDeterminant != 0)
        {
            int moveX = (int)Math.Round((mouseDelta.X * drag.ScreenZAxis.Y - mouseDelta.Y * drag.ScreenZAxis.X) / drag.ScreenBasisDeterminant);
            int moveZ = (int)Math.Round((drag.ScreenXAxis.X * mouseDelta.Y - drag.ScreenXAxis.Y * mouseDelta.X) / drag.ScreenBasisDeterminant);
            int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
            int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
            moveX = (int)Math.Clamp((long)moveX, -MaxHorizontalBlockCoordinate - (long)minX, MaxHorizontalBlockCoordinate - (long)maxX);
            moveZ = (int)Math.Clamp((long)moveZ, -MaxHorizontalBlockCoordinate - (long)minZ, MaxHorizontalBlockCoordinate - (long)maxZ);
            a = a with { X = a.X + moveX, Z = a.Z + moveZ };
            b = b with { X = b.X + moveX, Z = b.Z + moveZ };
        }
        _selectionA = a;
        _selectionB = b;
        UpdateSelectionInfo();
        UpdateSelectionVisual();
    }

    private static int GetCellAxis(Cell cell, string axis) => axis switch { "x" => cell.X, "y" => cell.Y, _ => cell.Z };

    private static Cell WithCellAxis(Cell cell, string axis, int value) => axis switch
    {
        "x" => cell with { X = value },
        "y" => cell with { Y = value },
        _ => cell with { Z = value }
    };

    private void ApplySelection_Click(object sender, RoutedEventArgs e) =>
        RunBuildAction("Selection", () =>
            ApplySelectionOperation((SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill"));

    private void DeleteSelectedArea() =>
        RunBuildAction("Selection", () => ApplySelectionOperation("Clear"));

    private void ApplySelectionOperation(string action)
    {
        if (_selectionA is null || _selectionB is null) { ShowStatus("Pick both selection corners first."); return; }
        var a = _selectionA.Value; var b = _selectionB.Value;
        int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        int minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        int minZ = Math.Min(a.Z, b.Z), maxZ = Math.Max(a.Z, b.Z);
        PushUndo();
        List<Cell>? changedCells = action is "Fill" or "Clear" ? null : new List<Cell>();
        int changedBlockCount = 0;
        HashSet<RenderChunkKey>? primarySelectionChunks =
            action is "Fill" or "Clear" ? new HashSet<RenderChunkKey>() : null;
        HashSet<RenderChunkKey>? dirtySelectionChunks =
            action is "Fill" or "Clear" ? new HashSet<RenderChunkKey>() : null;
        HashSet<RenderChunkKey>? lightSourceSelectionChunks =
            action is "Fill" or "Clear" ? new HashSet<RenderChunkKey>() : null;
        MicroCell[] clearedMicroCells = Array.Empty<MicroCell>();
        if (action == "Clear" && _smallVoxels.Count > 0)
        {
            var removedMicroCells = new List<MicroCell>();
            foreach (MicroCell cell in _smallVoxels.EnumerateBlockRegion(
                new Cell(minX, minY, minZ), new Cell(maxX, maxY, maxZ)))
            {
                if (RemoveSmallVoxel(cell))
                    removedMicroCells.Add(cell);
            }
            clearedMicroCells = removedMicroCells.ToArray();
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

            bool placed = ApplyPlaceCentersBatch(
                fillCenters,
                captureUndo: false,
                refreshBoundsMin: new Cell(minX, minY, minZ),
                refreshBoundsMax: new Cell(maxX, maxY, maxZ));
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
                if (action == "Fill")
                    changedBlockCount += SetVerticalVoxelSpan(
                        x, z, minY, maxY - minY + 1, SelectedBlock,
                        primarySelectionChunks!, dirtySelectionChunks!, lightSourceSelectionChunks!);
                else
                    changedBlockCount += RemoveVerticalVoxelSpan(
                        x, z, minY, maxY - minY + 1,
                        primarySelectionChunks!, dirtySelectionChunks!, lightSourceSelectionChunks!);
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
                if (SetVoxelChanged(cell, SelectedBlock)) changedCells!.Add(cell);
            }
        }

        if (action is "Fill" or "Clear")
        {
            if (clearedMicroCells.Length > 0)
                AddMicroCellChunkKeys(
                    clearedMicroCells, primarySelectionChunks!, dirtySelectionChunks!);

            if (dirtySelectionChunks!.Count > 0)
            {
                RefreshChunksForDirtyChunkKeys(
                    primarySelectionChunks!, dirtySelectionChunks!, lightSourceSelectionChunks!);
            }
        }
        else
        {
            RefreshChunksForCells(changedCells!);
        }
        ScheduleAutosave();
        ShowStatus($"Applied {action.ToLowerInvariant()} to selection.");
    }

}
