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
    private void AdvanceInteractiveFrameLegacy()
    {
        if (!_isInteractive || _interactiveMenuOpen || _twoDMode || !IsActive)
        {
            if (_isInteractive && (_interactiveMenuOpen || _twoDMode || !IsActive)) StopMovementFrames();
            return;
        }

        // Poll input on a steady 16 ms dispatcher timer. Use elapsed time rather
        // than assuming the timer is exact, and cap long pauses at 50 ms.
        long nowTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        double frameDelta = _lastMovementTimestamp == 0
            ? 0.0
            : (nowTimestamp - _lastMovementTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
        _lastMovementTimestamp = nowTimestamp;
        frameDelta = Math.Clamp(frameDelta, 0.0, HtmlMaxFrameDeltaSeconds);

        PollMovementKeys();
        bool cameraChanged = ConsumePendingRawLook();
        bool hasMovementInput = _pressedKeys.Count > 0;
        if (hasMovementInput && frameDelta > 0.0)
        {
            var forward = new Vector3D(-Math.Sin(_yaw), 0, -Math.Cos(_yaw));
            var right = new Vector3D(Math.Cos(_yaw), 0, -Math.Sin(_yaw));
            var move = new Vector3D();
            if (_pressedKeys.Contains(Key.W)) move += forward;
            if (_pressedKeys.Contains(Key.S)) move -= forward;
            if (_pressedKeys.Contains(Key.D)) move += right;
            if (_pressedKeys.Contains(Key.A)) move -= right;
            if (_pressedKeys.Contains(Key.Space)) move.Y += 1;
            if (_pressedKeys.Contains(Key.LeftShift) || _pressedKeys.Contains(Key.RightShift)) move.Y -= 1;

            if (move.LengthSquared > 1e-8)
            {
                move.Normalize();
                double speed = HtmlWalkSpeedBlocksPerSecond * _moveSpeed *
                    ((_pressedKeys.Contains(Key.LeftCtrl) || _pressedKeys.Contains(Key.RightCtrl)) ? HtmlSprintMultiplier : 1.0);
                cameraChanged |= MoveCameraWithCollision(move * (speed * frameDelta));
            }
        }

        // While the user is holding a placement/break button, keep the raycast
        // synchronized with the current camera every frame even when the camera
        // itself did not move during this interval.
        bool pointerAction = _leftDragging || _rightDragging;
        if (!cameraChanged && !pointerAction) return;

        if (cameraChanged)
        {
            UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        }

        Point aim = new(OpenGlViewport.ActualWidth / 2, OpenGlViewport.ActualHeight / 2);
        _lastPreviewPoint = aim;
        if (_leftDragging) HandleBreakMovement(aim);
        else if (_rightDragging) HandlePlaceMovement(aim);
        else if (cameraChanged) UpdatePreview(aim, minimumIntervalMilliseconds: 80);

        OpenGlViewport.InvalidateVisual();
    }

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
        candidate = new Point3D(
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
            if (_collisionOccupancy.IsOccupied(new Cell(bx, by, bz))) return false;
        return true;
    }

    private bool MoveCameraWithCollision(Vector3D delta)
    {
        Point3D before = _cameraEye;
        if (_noClip)
        {
            _cameraEye += delta;
            ClampCameraToWorld();
        }
        else
        {
            TryAxisMove(delta.X, 0, 0);
            TryAxisMove(0, delta.Y, 0);
            TryAxisMove(0, 0, delta.Z);
        }
        return (_cameraEye - before).LengthSquared > 1e-12;
    }

    private void TryAxisMove(double x, double y, double z)
    {
        var candidate = _cameraEye + new Vector3D(x, y, z);
        double maxY = WorldHeight + CameraBoundaryPadding - CameraBoundaryInset;
        candidate = new Point3D(
            Math.Clamp(candidate.X, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate),
            Math.Clamp(candidate.Y, PlayerEyeHeight, maxY),
            Math.Clamp(candidate.Z, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate));
        if (CanCameraOccupy(candidate)) _cameraEye = candidate;
    }

    private bool CanCameraOccupy(Point3D eye)
    {
        // The world build plane is y=0. Keep the player's feet at or above it
        // even in noclip mode; normal block collision raises the player above
        // any solid blocks placed on that plane.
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
            if (_voxels.ContainsKey(new Cell(bx, by, bz))) return false;
        return true;
    }

    private void ClampCameraToWorld()
    {
        _cameraEye = new Point3D(
            Math.Clamp(_cameraEye.X, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate),
            Math.Clamp(_cameraEye.Y, PlayerEyeHeight, WorldHeight + CameraBoundaryPadding - CameraBoundaryInset),
            Math.Clamp(_cameraEye.Z, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate));
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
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
        if (e.Key == Key.E && Keyboard.FocusedElement is not TextBox)
        {
            // ComboBox focus must not trap the inventory/brush-menu shortcut.
            // Text fields remain exempt so typing the letter E is safe.
            if (!e.IsRepeat) ToggleSidebar();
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
        if (_isInteractive && !_interactiveMenuOpen && IsMovementKey(e.Key) && _pressedKeys.Add(e.Key))
        {
            StartMovementFrames();
            OpenGlViewport.InvalidateVisual();
            e.Handled = true;
        }
    }

    private static bool IsAltKeyEvent(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        return key == Key.LeftAlt || key == Key.RightAlt;
    }

    private static bool IsMovementKey(Key key) => key is Key.W or Key.A or Key.S or Key.D or Key.Space or Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl;

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        _pressedKeys.Remove(e.Key);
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
        _redo.Push(_voxels.ToDictionary(p => p.Key, p => p.Value.Id));
        _smallRedo.Push(_smallVoxels.ToDictionary(p => p.Key, p => p.Value.Id));
        RestoreSnapshot(_undo.Pop(), _smallUndo.Pop());
        ShowStatus("Undo.");
        ScheduleAutosave();
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_voxels.ToDictionary(p => p.Key, p => p.Value.Id));
        _smallUndo.Push(_smallVoxels.ToDictionary(p => p.Key, p => p.Value.Id));
        RestoreSnapshot(_redo.Pop(), _smallRedo.Pop());
        ShowStatus("Redo.");
        ScheduleAutosave();
    }

    private void PushUndo()
    {
        _undo.Push(_voxels.ToDictionary(p => p.Key, p => p.Value.Id));
        _smallUndo.Push(_smallVoxels.ToDictionary(p => p.Key, p => p.Value.Id));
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

    private void RestoreSnapshot(Dictionary<Cell, string> snapshot, Dictionary<MicroCell, string>? smallSnapshot = null)
    {
        var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
        var targetSmall = smallSnapshot ?? new Dictionary<MicroCell, string>();
        var changedCells = new List<Cell>();
        var changedMicroCells = new List<MicroCell>();

        // Remove micro-blocks that are absent from the target snapshot or are covered
        // by a restored full-size block before reconciling the large-block map.
        foreach (var cell in _smallVoxels.Keys.ToArray())
        {
            bool remove = snapshot.ContainsKey(ToBlockCell(cell)) ||
                !targetSmall.TryGetValue(cell, out string? targetId) ||
                !_smallVoxels.TryGetValue(cell, out var current) ||
                !string.Equals(current.Id, targetId, StringComparison.OrdinalIgnoreCase);
            if (remove && RemoveSmallVoxel(cell)) changedMicroCells.Add(cell);
        }

        foreach (var cell in _voxels.Keys.ToArray())
        {
            bool keep = snapshot.TryGetValue(cell, out string? targetId) &&
                string.Equals(_voxels[cell].Id, targetId, StringComparison.OrdinalIgnoreCase);
            if (!keep && RemoveVoxel(cell)) changedCells.Add(cell);
        }

        foreach (var pair in snapshot)
        {
            if (!InBounds(pair.Key) || !blocksById.TryGetValue(pair.Value, out var block)) continue;
            if (_voxels.TryGetValue(pair.Key, out var current) &&
                string.Equals(current.Id, block.Id, StringComparison.OrdinalIgnoreCase)) continue;
            SetVoxel(pair.Key, block);
            changedCells.Add(pair.Key);
        }

        foreach (var pair in targetSmall)
        {
            if (!InMicroBounds(pair.Key) || !blocksById.TryGetValue(pair.Value, out var block) ||
                _voxels.ContainsKey(ToBlockCell(pair.Key))) continue;
            if (_smallVoxels.TryGetValue(pair.Key, out var current) &&
                string.Equals(current.Id, block.Id, StringComparison.OrdinalIgnoreCase)) continue;
            if (SetSmallVoxel(pair.Key, block)) changedMicroCells.Add(pair.Key);
        }

        if (changedCells.Count > 0) RefreshChunksForCells(changedCells, immediateBuild: false);
        if (changedMicroCells.Count > 0) RefreshChunksForMicroCells(changedMicroCells, immediateBuild: false);
        if (changedCells.Count == 0 && changedMicroCells.Count == 0)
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
