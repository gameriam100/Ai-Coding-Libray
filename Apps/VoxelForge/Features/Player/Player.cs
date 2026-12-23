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
    private bool MoveCameraWithCollisionSimulation(ref Point3D eye, Vector3D delta)
    {
        Point3D before = eye;
        if (_noClip)
        {
            eye += delta;
            eye = new Point3D(
                eye.X,
                Math.Clamp(eye.Y, PlayerEyeHeight, WorldHeight + CameraBoundaryPadding - CameraBoundaryInset),
                eye.Z);
        }
        else
        {
            TryAxisMoveSimulation(ref eye, delta.X, 0, 0);
            TryAxisMoveSimulation(ref eye, 0, delta.Y, 0);
            TryAxisMoveSimulation(ref eye, 0, 0, delta.Z);
        }
        return (eye - before).LengthSquared > 1e-12;
    }

    private void TryAxisMoveSimulation(ref Point3D eye, double x, double y, double z)
    {
        var candidate = eye + new Vector3D(x, y, z);
        candidate = _isBuildingCustomBlock
            ? new Point3D(Math.Clamp(candidate.X, PlayerWidth / 2, 16 - PlayerWidth / 2), Math.Clamp(candidate.Y, PlayerEyeHeight, 16 + PlayerEyeHeight), Math.Clamp(candidate.Z, PlayerWidth / 2, 16 - PlayerWidth / 2))
            : new Point3D(
                Math.Clamp(candidate.X, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate),
                Math.Clamp(candidate.Y, PlayerEyeHeight, WorldHeight + CameraBoundaryPadding - CameraBoundaryInset),
                Math.Clamp(candidate.Z, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate));
        if (CanCameraOccupySimulation(candidate)) eye = candidate;
    }

    private bool CanCameraOccupySimulation(Point3D eye)
    {
        if (eye.Y - PlayerEyeHeight < -1e-6) return false;
        double radius = PlayerWidth / 2;
        double feet = eye.Y - PlayerEyeHeight;
        double head = feet + PlayerHeight;
        int minX = (int)Math.Floor(eye.X - radius + 0.0001), maxX = (int)Math.Floor(eye.X + radius - 0.0001);
        int minY = (int)Math.Floor(feet + 0.0001), maxY = (int)Math.Floor(head - 0.0001);
        int minZ = (int)Math.Floor(eye.Z - radius + 0.0001), maxZ = (int)Math.Floor(eye.Z + radius - 0.0001);
        for (int bx = minX; bx <= maxX; bx++)
        for (int by = minY; by <= maxY; by++)
        for (int bz = minZ; bz <= maxZ; bz++)
        {
            bool fullBlockOccupied = _collisionOccupancy.IsOccupied(new Cell(bx, by, bz));
            bool hasCustomShape = _customShapeCollision.TryGetValue(new Cell(bx, by, bz), out ReadOnlyMemory<ulong> customShape);

            // Player simulation runs on a worker thread. Collision queries use
            // immutable custom-shape snapshots and atomic occupancy maps rather
            // than reading the editor-owned RLE/microvoxel dictionaries.
            if (fullBlockOccupied && !hasCustomShape)
                return false;

            // Test the intersecting microcell AABB as packed row masks.
            int microMinX = Math.Max(bx * 16, (int)Math.Floor((eye.X - radius + 0.0001) * 16));
            int microMaxX = Math.Min(bx * 16 + 15, (int)Math.Floor((eye.X + radius - 0.0001) * 16));
            int microMinY = Math.Max(by * 16, (int)Math.Floor((feet + 0.0001) * 16));
            int microMaxY = Math.Min(by * 16 + 15, (int)Math.Floor((head - 0.0001) * 16));
            int microMinZ = Math.Max(bz * 16, (int)Math.Floor((eye.Z - radius + 0.0001) * 16));
            int microMaxZ = Math.Min(bz * 16 + 15, (int)Math.Floor((eye.Z + radius - 0.0001) * 16));
            if (microMinX > microMaxX || microMinY > microMaxY || microMinZ > microMaxZ)
                continue;

            int localMinX = microMinX - bx * 16, localMaxX = microMaxX - bx * 16;
            int localMinY = microMinY - by * 16, localMaxY = microMaxY - by * 16;
            int localMinZ = microMinZ - bz * 16, localMaxZ = microMaxZ - bz * 16;
            if (customShape.Length == 64 &&
                CollisionOccupancyMap.IntersectsPackedBox(customShape.Span,
                    localMinX, localMinY, localMinZ, localMaxX, localMaxY, localMaxZ))
                return false;

            if (_microCollisionOccupancy.IntersectsOccupiedBox(
                new Cell(microMinX, microMinY, microMinZ),
                new Cell(microMaxX, microMaxY, microMaxZ)))
                return false;
        }
        return true;
    }

    private void ClampCameraToWorld()
    {
        _cameraEye = _isBuildingCustomBlock
            ? new Point3D(Math.Clamp(_cameraEye.X, PlayerWidth / 2, 16 - PlayerWidth / 2), Math.Clamp(_cameraEye.Y, PlayerEyeHeight, 16 + PlayerEyeHeight), Math.Clamp(_cameraEye.Z, PlayerWidth / 2, 16 - PlayerWidth / 2))
            : new Point3D(
                Math.Clamp(_cameraEye.X, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate),
                Math.Clamp(_cameraEye.Y, PlayerEyeHeight, WorldHeight + CameraBoundaryPadding - CameraBoundaryInset),
                Math.Clamp(_cameraEye.Z, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate));
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_editorStateInitialized) { e.Handled = true; return; }
        if (!_isInteractive && (e.Key == Key.LeftShift || e.Key == Key.RightShift) && !e.IsRepeat &&
            Keyboard.FocusedElement is not TextBox && Keyboard.FocusedElement is not ComboBox)
        {
            _axisLockEnabled = !_axisLockEnabled;
            _strokeShiftLockActive = false;
            _strokeLineAxis = null;
            _strokeLineAnchorCell = _strokeLastCenter ?? _strokeStartCell;
            ShowStatus(_axisLockEnabled ? "Axis lock ON." : "Axis lock OFF.");
            _lastPreviewSignature = null;
            UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        }
        if (e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { Undo(); e.Handled = true; return; }
        if ((e.Key == Key.Y && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) || (e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control | ModifierKeys.Shift))) { Redo(); e.Handled = true; return; }
        if (e.Key == Key.Escape && _selectionPickMode != 0)
        {
            CancelSelectionPick();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _isInteractive && _interactiveMenuOpen) { CloseInteractiveMenu(); e.Handled = true; return; }
        if (e.Key == Key.Escape && _isInteractive) { ExitInteractiveMode(); e.Handled = true; return; }
        if (e.Key == Key.E)
        {
            if (Keyboard.FocusedElement is TextBox or ComboBox) return;
            if (!e.IsRepeat) TogglePlayerMenu();
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is ComboBox) return;
        if (IsAltKeyEvent(e))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _lastPreviewSignature = null;
                UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
            }));
            return;
        }
        if (e.Key == Key.D1 || e.Key == Key.NumPad1)
        {
            _connectedBlocks = !_connectedBlocks;
            _suppressUiEvents = true; ConnectedBlocksBox.IsChecked = _connectedBlocks; _suppressUiEvents = false;
            ShowStatus(_connectedBlocks ? "Connected blocks on." : "Connected blocks off.");
            SaveUserSettings();
            return;
        }
        if (e.Key == Key.Home) { ResetCamera(); e.Handled = true; return; }
        if (_isInteractive && !_interactiveMenuOpen && IsMovementKey(e.Key) && !e.IsRepeat)
        {
            StartMovementFrames();
            OpenGlViewport.InvalidateVisual();
            e.Handled = true;
        }
    }

    private void TogglePlayerMenu()
    {
        if (!_editorStateInitialized) return;
        if (_isInteractive)
        {
            if (_interactiveMenuOpen) CloseInteractiveMenu();
            else OpenInteractiveMenu();
        }
        else if (GuiPanel.Visibility == Visibility.Visible)
        {
            EnterInteractiveMode();
        }
        else
        {
            GuiPanel.Visibility = Visibility.Visible;
            UpdateViewportHudVisibility();
        }
    }

    private void RenderHost_MenuToggleRequested()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (Keyboard.FocusedElement is TextBox or ComboBox) return;
                TogglePlayerMenu();
            }));
        }
        catch (InvalidOperationException) { }
    }

    private static bool IsAltKeyEvent(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        return key == Key.LeftAlt || key == Key.RightAlt;
    }

    private static bool IsMovementKey(Key key) => key is Key.W or Key.A or Key.S or Key.D or Key.Space or Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl;

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (IsAltKeyEvent(e))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _lastPreviewSignature = null;
                UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
            }));
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    private void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_voxels.CaptureSnapshot());
        _smallRedo.Push(_smallVoxels.ToDictionary(p => p.Key, p => _materials.GetBlock(p.Value).Id));
        RestoreSnapshot(_undo.Pop(), _smallUndo.Pop());
        ShowStatus("Undo.");
        ScheduleAutosave();
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_voxels.CaptureSnapshot());
        _smallUndo.Push(_smallVoxels.ToDictionary(p => p.Key, p => _materials.GetBlock(p.Value).Id));
        RestoreSnapshot(_redo.Pop(), _smallRedo.Pop());
        ShowStatus("Redo.");
        ScheduleAutosave();
    }

    private void PushUndo()
    {
        _undo.Push(_voxels.CaptureSnapshot());
        _smallUndo.Push(_smallVoxels.ToDictionary(p => p.Key, p => _materials.GetBlock(p.Value).Id));
        while (_undo.Count > 40)
        {
            var keep = _undo.Reverse().Take(40).Reverse().ToList();
            _undo.Clear();
            foreach (var item in keep) _undo.Push(item);
            var smallKeep = _smallUndo.Reverse().Take(40).Reverse().ToList();
            _smallUndo.Clear();
            foreach (var item in smallKeep) _smallUndo.Push(item);
        }
        _redo.Clear();
        _smallRedo.Clear();
    }

    private void RestoreSnapshot(RleVoxelWorld.Snapshot snapshot, Dictionary<MicroCell, string>? smallSnapshot = null)
    {
        var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
        var targetSmall = smallSnapshot ?? new Dictionary<MicroCell, string>();
        var changedCellSet = new HashSet<Cell>();
        var changedMicroCells = new List<MicroCell>();

        foreach (KeyValuePair<Cell, BlockDefinition> pair in _voxels)
        {
            if (!snapshot.TryGetValue(pair.Key, out BlockDefinition target) ||
                !string.Equals(pair.Value.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                changedCellSet.Add(pair.Key);
        }

        foreach (KeyValuePair<Cell, BlockDefinition> pair in snapshot)
        {
            if (!_voxels.TryGetValue(pair.Key, out BlockDefinition current) ||
                !string.Equals(pair.Value.Id, current.Id, StringComparison.OrdinalIgnoreCase))
                changedCellSet.Add(pair.Key);
        }

        foreach (var cell in _smallVoxels.Keys.ToArray())
        {
            bool remove = snapshot.ContainsKey(ToBlockCell(cell)) ||
                !targetSmall.TryGetValue(cell, out string? targetId) ||
                !_smallVoxels.TryGetValue(cell, out var current) ||
                !string.Equals(_materials.GetBlock(current).Id, targetId, StringComparison.OrdinalIgnoreCase);
            if (remove && RemoveSmallVoxel(cell)) changedMicroCells.Add(cell);
        }

        if (changedCellSet.Count > 0)
        {
            _voxels.RestoreSnapshot(snapshot);
            RebuildChunkIndex();
        }

        foreach (var pair in targetSmall)
        {
            if (!InMicroBounds(pair.Key) || !blocksById.TryGetValue(pair.Value, out var block) ||
                _voxels.ContainsKey(ToBlockCell(pair.Key))) continue;
            if (_smallVoxels.TryGetValue(pair.Key, out ushort current) &&
                current == _materials.GetId(block)) continue;
            if (SetSmallVoxel(pair.Key, block)) changedMicroCells.Add(pair.Key);
        }

        if (changedCellSet.Count > 0)
            RefreshChunksForCells(changedCellSet, immediateBuild: false);
        if (changedMicroCells.Count > 0)
            RefreshChunksForMicroCells(changedMicroCells, immediateBuild: false);
        if (changedCellSet.Count == 0 && changedMicroCells.Count == 0)
        {
            UpdateStats();
            UpdateSelectionVisual();
        }
        _lastPreviewSignature = null;
        OpenGlViewport?.InvalidateVisual();
    }

    private void UpdateSelectionAfterLoad()
    {
        if (_selectionA is { } a && !InBounds(a)) _selectionA = null;
        if (_selectionB is { } b && !InBounds(b)) _selectionB = null;
        UpdateSelectionInfo();
        UpdateSelectionVisual();
    }

}
