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
        PlayerPosition before = new(eye.X, eye.Y, eye.Z);
        PlayerCollisionBounds bounds = _isBuildingCustomBlock
            ? new PlayerCollisionBounds(
                PlayerWidth / 2, 16 - PlayerWidth / 2,
                PlayerEyeHeight, 16 + PlayerEyeHeight,
                PlayerWidth / 2, 16 - PlayerWidth / 2)
            : new PlayerCollisionBounds(
                -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate,
                PlayerEyeHeight, WorldHeight + CameraBoundaryPadding - CameraBoundaryInset,
                -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);

        PlayerPosition moved = PlayerCollisionResolver.Move(
            before,
            new PlayerPosition(delta.X, delta.Y, delta.Z),
            _noClip,
            PlayerWidth, PlayerHeight, PlayerEyeHeight,
            bounds,
            _collisionOccupancy, _microCollisionOccupancy, _customShapeCollision,
            (min, max) => _smallVoxels.HasCompressedRegionIn(
                new MicroVoxelRegionBounds(min.X, min.Y, min.Z, max.X, max.Y, max.Z)));
        eye = new Point3D(moved.X, moved.Y, moved.Z);
        return (moved.X - before.X) * (moved.X - before.X) +
               (moved.Y - before.Y) * (moved.Y - before.Y) +
               (moved.Z - before.Z) * (moved.Z - before.Z) > 1e-12;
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
        Key pressedKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_isGeneratingVolume)
        {
            if (pressedKey == Key.Escape)
                GenerateCancel_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        bool gameplayInput = _isInteractive && !_interactiveMenuOpen;
        bool textInputFocused = Keyboard.FocusedElement is TextBox or ComboBox;
        bool axisLockKey = pressedKey == Key.L;
        if (axisLockKey && !_interactiveMenuOpen && !e.IsRepeat && (!textInputFocused || gameplayInput))
        {
            ToggleAxisLock();
            if (gameplayInput) { e.Handled = true; return; }
        }
        bool controlHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shiftHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool altHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        // A dropdown keeps focus after use in Spectate; only real typing blocks undo/redo.
        bool typingText = Keyboard.FocusedElement is TextBox;
        if (!typingText && controlHeld && !altHeld && pressedKey == Key.U)
        {
            if (shiftHeld) Redo();
            else Undo();
            e.Handled = true;
            return;
        }
        if (pressedKey == Key.Z && controlHeld && !shiftHeld && !typingText) { Undo(); e.Handled = true; return; }
        if (((pressedKey == Key.Y && controlHeld) ||
             (pressedKey == Key.Z && controlHeld && shiftHeld)) && !typingText)
        { Redo(); e.Handled = true; return; }
        if (pressedKey == Key.Escape && _selectionPickMode != 0)
        {
            CancelSelectionPick();
            e.Handled = true;
            return;
        }
        if (pressedKey == Key.Escape && _isInteractive && _interactiveMenuOpen) { CloseInteractiveMenu(); e.Handled = true; return; }
        if (pressedKey == Key.Escape && _isInteractive) { ExitInteractiveMode(); e.Handled = true; return; }
        bool selectionDeleteKey = pressedKey is Key.Back or Key.Delete;
        if (!textInputFocused && selectionDeleteKey &&
            BuildModeRules.UsesRegionSelection(_editorMode) &&
            _selectionA is Cell && _selectionB is Cell)
        {
            DeleteSelectedArea();
            e.Handled = true;
            return;
        }
        if (gameplayInput && pressedKey == Key.Enter && _editorMode == "Selection")
        {
            if (_selectionA is Cell && _selectionB is Cell)
                ApplySelection_Click(this, new RoutedEventArgs());
            else
                ShowStatus("Right-click Position 1 and Position 2 before pressing Enter.");
            e.Handled = true;
            return;
        }
        if (pressedKey == Key.E)
        {
            if (textInputFocused && !gameplayInput) return;
            if (!e.IsRepeat) TogglePlayerMenu();
            e.Handled = true;
            return;
        }
        if (textInputFocused && !gameplayInput) return;
        if (IsAltKeyEvent(e))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _lastPreviewSignature = null;
                UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
            }));
            return;
        }
        int slot = pressedKey is >= Key.D1 and <= Key.D9 ? pressedKey - Key.D1
            : pressedKey is >= Key.NumPad1 and <= Key.NumPad9 ? pressedKey - Key.NumPad1 : -1;
        if (slot >= 0)
        {
            SelectHotbarSlot(slot);
            e.Handled = true;
            return;
        }
        if (pressedKey == Key.Home) { ResetCamera(); e.Handled = true; return; }
        if (gameplayInput && IsMovementKey(pressedKey) && !e.IsRepeat)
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
                if ((!_isInteractive || _interactiveMenuOpen) &&
                    Keyboard.FocusedElement is TextBox or ComboBox) return;
                TogglePlayerMenu();
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void ToggleAxisLock()
    {
        _axisLockEnabled = !_axisLockEnabled;
        _strokeShiftLockActive = false;
        _strokeLineAxis = null;
        _strokeLineAnchorCell = _strokeLastCenter ?? _strokeStartCell;
        ShowStatus(_axisLockEnabled
            ? "Axis lock enabled. Building strokes stay on a straight axis; press L again to disable."
            : "Axis lock disabled. Building strokes can move freely across the target plane.");
        UpdateFirstPersonInputStatusOverlay();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void UpdateFirstPersonInputStatusOverlay()
    {
        if (_diagnosticsHudOverlay is null) return;
        _diagnosticsHudOverlay.FirstPersonInputText.Text =
            _isInteractive && !_interactiveMenuOpen
                ? $"Axis lock {(_axisLockEnabled ? "ON" : "OFF")} · Press L to toggle · Hold either Shift key to descend"
                : "First-person input: idle";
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

    private Dictionary<MicroCell, string> CaptureMaterializedSmallSnapshot() =>
        _smallVoxels.CaptureMaterializedCells().ToDictionary(
            pair => pair.Key, pair => _materials.GetBlock(pair.Value).Id);

    private void Undo()
    {
        if (_isGeneratingVolume || _undo.Count == 0) return;
        _redo.Push(_voxels.CaptureSnapshot());
        _smallRedo.Push(CaptureMaterializedSmallSnapshot());
        _compressedRedo.Push(_smallVoxels.CaptureCompressedRegions().ToArray());
        RestoreSnapshot(_undo.Pop(), _smallUndo.Pop(), _compressedUndo.Pop());
        ShowStatus("Undo.");
        ScheduleAutosave();
    }

    private void Redo()
    {
        if (_isGeneratingVolume || _redo.Count == 0) return;
        _undo.Push(_voxels.CaptureSnapshot());
        _smallUndo.Push(CaptureMaterializedSmallSnapshot());
        _compressedUndo.Push(_smallVoxels.CaptureCompressedRegions().ToArray());
        RestoreSnapshot(_redo.Pop(), _smallRedo.Pop(), _compressedRedo.Pop());
        ShowStatus("Redo.");
        ScheduleAutosave();
    }

    private void PushUndo()
    {
        _undo.Push(_voxels.CaptureSnapshot());
        _smallUndo.Push(CaptureMaterializedSmallSnapshot());
        _compressedUndo.Push(_smallVoxels.CaptureCompressedRegions().ToArray());
        while (_undo.Count > 40)
        {
            var keep = _undo.Reverse().Take(40).Reverse().ToList();
            _undo.Clear();
            foreach (var item in keep) _undo.Push(item);
            var smallKeep = _smallUndo.Reverse().Take(40).Reverse().ToList();
            _smallUndo.Clear();
            foreach (var item in smallKeep) _smallUndo.Push(item);
            var compressedKeep = _compressedUndo.Reverse().Take(40).Reverse().ToList();
            _compressedUndo.Clear();
            foreach (var item in compressedKeep) _compressedUndo.Push(item);
        }
        _redo.Clear();
        _smallRedo.Clear();
        _compressedRedo.Clear();
    }

    private void RestoreSnapshot(
        RleVoxelWorld.Snapshot snapshot,
        Dictionary<MicroCell, string>? smallSnapshot = null,
        IReadOnlyList<MicroVoxelRegionDescriptor>? compressedSnapshot = null)
    {
        var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
        var targetSmall = smallSnapshot ?? new Dictionary<MicroCell, string>();
        IReadOnlyList<MicroVoxelRegionDescriptor> targetCompressed =
            compressedSnapshot ?? Array.Empty<MicroVoxelRegionDescriptor>();
        MicroVoxelRegionDescriptor[] previousCompressed =
            _smallVoxels.CaptureCompressedRegions().ToArray();
        var changedCellSet = new HashSet<Cell>();
        var changedMicroCells = new List<MicroCell>();
        bool compressedChanged =
            previousCompressed.Length != targetCompressed.Count ||
            !previousCompressed.SequenceEqual(targetCompressed);
        MicroVoxelRegionBounds[] compressedDirtyBounds = compressedChanged
            ? previousCompressed.Concat(targetCompressed).Select(region => region.Bounds).Distinct().ToArray()
            : Array.Empty<MicroVoxelRegionBounds>();

        // Descriptor pages are restored as immutable region snapshots. Clear them
        // before reconciling materialized cells so cell removal never expands a
        // large descriptor as a side effect of undo/redo.
        _smallVoxels.ClearCompressedRegions();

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

        foreach (MicroCell cell in _smallVoxels.CaptureMaterializedCells().Select(pair => pair.Key))
        {
            bool remove = snapshot.ContainsKey(ToBlockCell(cell)) ||
                !targetSmall.TryGetValue(cell, out string? targetId) ||
                !_smallVoxels.TryGetValue(cell, out ushort current) ||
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

        _smallVoxels.RestoreCompressedRegions(targetCompressed, notifyRenderChunks: false);

        if (changedCellSet.Count > 0)
            RefreshChunksForCells(changedCellSet, immediateBuild: false);
        if (changedMicroCells.Count > 0)
            RefreshChunksForMicroCells(changedMicroCells, immediateBuild: false);
        if (compressedChanged)
            RefreshChunksForCompressedMicroRegions(compressedDirtyBounds, immediateBuild: false);
        if (changedCellSet.Count == 0 && changedMicroCells.Count == 0 && !compressedChanged)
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
