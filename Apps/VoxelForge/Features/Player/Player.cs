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
        bool gameplayInput = _isInteractive && !_interactiveMenuOpen;
        bool textInputFocused = TextEntryFocused;
        bool axisLockKey = pressedKey == Key.L;
        if (axisLockKey && !_interactiveMenuOpen && !e.IsRepeat && (!textInputFocused || gameplayInput))
        {
            ToggleAxisLock();
            e.Handled = true;
            return;
        }
        bool controlHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shiftHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool altHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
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
        if (pressedKey == Key.Escape && _pickArmed)
        {
            SetPickArmed(false);
            e.Handled = true;
            return;
        }
        if (pressedKey == Key.Escape && _ghostClip is not null)
        {
            CancelGhost();
            e.Handled = true;
            return;
        }
        if (controlHeld && !altHeld && !typingText && pressedKey is Key.C or Key.X or Key.V &&
            (!_isInteractive || BuildModeRules.UsesRegionSelection(_editorMode)))
        {
            if (!e.IsRepeat)
            {
                if (pressedKey == Key.C) _ = CopySelectionAsync();
                else if (pressedKey == Key.X) _ = CutSelectionAsync();
                else PasteClipboard();
            }
            e.Handled = true;
            return;
        }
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
                ShowStatus("Pick 2 corners");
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
        // Ctrl is also sprint: while walking it must not swallow rotate and flip.
        if (pressedKey is Key.R or Key.F && (!controlHeld || gameplayInput) && !altHeld)
        {
            if (!e.IsRepeat) TransformPlacement(flip: pressedKey == Key.F);
            e.Handled = true;
            return;
        }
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

    /// <summary>A closed dropdown keeps focus after use; it must not eat the shortcuts.</summary>
    private static bool TextEntryFocused =>
        Keyboard.FocusedElement is TextBox or ComboBoxItem or ComboBox { IsDropDownOpen: true };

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
                if ((!_isInteractive || _interactiveMenuOpen) && TextEntryFocused) return;
                TogglePlayerMenu();
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void ToggleAxisLock()
    {
        _axisLockEnabled = !_axisLockEnabled;
        Ui.SetSelected(AxisLockButton, _axisLockEnabled);
        _strokeShiftLockActive = false;
        _strokeLineAxis = null;
        _strokeLineAnchorCell = _strokeLastCenter ?? _strokeStartCell;
        ShowStatus(_axisLockEnabled ? "Axis lock on" : "Axis lock off");
        UpdateFirstPersonInputStatusOverlay();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void AxisLockButton_Click(object sender, RoutedEventArgs e) => ToggleAxisLock();

    private void UpdateFirstPersonInputStatusOverlay()
    {
        if (_diagnosticsHudOverlay is null) return;
        _diagnosticsHudOverlay.FirstPersonInputText.Text =
            _isInteractive && !_interactiveMenuOpen
                ? (_axisLockEnabled ? "Axis lock on" : "Axis lock off")
                : "Walk idle";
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

    /// <summary>Block lights of each history step; the snapshot record holds the voxels.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<WorldEditHistorySnapshot,
        Dictionary<Cell, BlockAttributeState>> _historyLights = new();
    /// <summary>Cells whose light a tool changed, which may keep their block.</summary>
    private readonly HashSet<Cell> _lightCellsEdited = [];

    private WorldEditHistorySnapshot CaptureWorldEditHistorySnapshot()
    {
        var snapshot = new WorldEditHistorySnapshot(
            _voxels.CaptureSnapshot(),
            CaptureMaterializedSmallSnapshot(),
            // The published array is never changed, so unchanged steps share it.
            _smallVoxels.CaptureCompressedRegions() as MicroVoxelRegionDescriptor[] ??
                _smallVoxels.CaptureCompressedRegions().ToArray());
        _historyLights.Add(snapshot, new Dictionary<Cell, BlockAttributeState>(_blockAttributes));
        return snapshot;
    }

    // Asked again for every kept step on each edit, so each answer is kept.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<WorldEditHistorySnapshot,
        System.Runtime.CompilerServices.StrongBox<long>> _historyCosts = new();

    private long HistoryCost(WorldEditHistorySnapshot snapshot, ISet<object> counted) =>
        _historyCosts.GetValue(snapshot, s => new(
            s.Blocks.Storage.EstimatedBytes + 64L * s.MaterializedSmallBlocks.Count +
            (_historyLights.TryGetValue(s, out var lights) ? 32L * lights.Count : 0))).Value +
        MicroVoxelRegionDescriptor.EstimatedBytes(snapshot.CompressedSmallBlocks, counted);

    /// <summary>An eighth of the memory, within 128 MB and 1.5 GB.</summary>
    private static long HistoryBudgetBytes() =>
        Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8, 128L << 20, 1536L << 20);

    private void Undo()
    {
        if (!_editHistory.CanUndo ||
            !_editHistory.TryUndo(CaptureWorldEditHistorySnapshot(), out WorldEditHistorySnapshot snapshot))
            return;

        RestoreHistory(snapshot);
        ShowStatus("Undo");
        ScheduleAutosave();
    }

    private void Redo()
    {
        if (!_editHistory.CanRedo ||
            !_editHistory.TryRedo(CaptureWorldEditHistorySnapshot(), out WorldEditHistorySnapshot snapshot))
            return;

        RestoreHistory(snapshot);
        ShowStatus("Redo");
        ScheduleAutosave();
    }

    private void PushUndo() =>
        _editHistory.PushUndo(CaptureWorldEditHistorySnapshot());

    private void RestoreHistory(WorldEditHistorySnapshot snapshot)
    {
        var changed = new HashSet<Cell>(_lightCellsEdited);
        foreach (KeyValuePair<Cell, BlockDefinition> pair in _voxels)
            if (!snapshot.Blocks.TryGetValue(pair.Key, out BlockDefinition target) || target.Id != pair.Value.Id)
                changed.Add(pair.Key);
        foreach (KeyValuePair<Cell, BlockDefinition> pair in snapshot.Blocks)
            if (!_voxels.ContainsKey(pair.Key)) changed.Add(pair.Key);

        RestoreSnapshot(snapshot.Blocks, snapshot.MaterializedSmallBlocks, snapshot.CompressedSmallBlocks);

        if (!_historyLights.TryGetValue(snapshot, out var lights)) return;
        var relit = new List<Cell>();
        foreach (Cell cell in changed)
        {
            bool had = _blockAttributes.TryGetValue(cell, out BlockAttributeState now);
            if (lights.TryGetValue(cell, out BlockAttributeState wanted) && _voxels.ContainsKey(cell))
            {
                if (had && now.Equals(wanted)) continue;
                _blockAttributes[cell] = wanted;
            }
            else if (!_blockAttributes.Remove(cell)) continue;
            relit.Add(cell);
        }
        if (relit.Count > 0) RefreshChunksForCells(relit, immediateBuild: false, chunkPadding: 1);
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
