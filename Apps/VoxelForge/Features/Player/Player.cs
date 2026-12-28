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

    // Undo keeps only what a step changed. The newest undo step is the journal: the block,
    // microvoxel and light stores record the old value of everything written after it.
    private EditStep? _journalStep;
    // Asked again for every kept step on each edit, so a closed step's answer is kept.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<EditStep,
        System.Runtime.CompilerServices.StrongBox<long>> _historyCosts = new();
    /// <summary>Smaller steps are undone at once, larger ones are prepared on a worker.</summary>
    private const int ImmediateHistorySize = 4096;

    private void AttachJournal(EditStep? step)
    {
        _journalStep = step;
        if (step is not null) _historyCosts.Remove(step);
        _voxels.Storage.Journal = step;
        _smallVoxels.Journal = step;
        _blockAttributes.Changing = step is null ? null : (cell, old) =>
            step.RecordLight(cell, old is { } light ? new LightValue(light.LightEnabled, light.LightRange) : null);
    }

    private void AttachHistoryJournal() =>
        AttachJournal(_editHistory.TryPeekUndo(out EditStep step) ? step : null);

    /// <summary>Starts a new step here; keep it with PushUndo if something changes.</summary>
    private EditStep CaptureWorldEditHistorySnapshot()
    {
        var step = new EditStep();
        AttachJournal(step);
        return step;
    }

    private long HistoryCost(EditStep step, ISet<object> counted) =>
        (step == _journalStep ? step.OwnBytes() : _historyCosts.GetValue(step, s => new(s.OwnBytes())).Value) +
        (step.Regions is { } regions ? MicroVoxelRegionDescriptor.EstimatedBytes(regions, counted) : 0);

    /// <summary>An eighth of the memory, within 128 MB and 1.5 GB.</summary>
    private static long HistoryBudgetBytes() =>
        Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8, 128L << 20, 1536L << 20);

    private void Undo() { PlayUi("tool_undo"); StepHistory(undo: true); }
    private void Redo() { PlayUi("tool_redo"); StepHistory(undo: false); }

    private void PushUndo() =>
        _editHistory.PushUndo(CaptureWorldEditHistorySnapshot());

    private bool _historyStepBusy;

    /// <summary>
    /// A job that writes into the newest step. Steps hold only what changed, so undo, redo
    /// and a step of another edit have to wait until it is done. A volume being generated
    /// is no such job: it writes nothing until it is swapped in as one edit.
    /// </summary>
    private bool WorldJobRunning => _selectionOperationInProgress || _connectedActionInProgress ||
        _worldGate.IsBusy;

    private async void StepHistory(bool undo)
    {
        if (_historyStepBusy) return;
        // While a tool is still working, undo takes that back and nothing else.
        if (_selectionOperationCancellation is { } running)
        {
            if (undo) running.Cancel();
            return;
        }
        if (WorldJobRunning) { ShowStatus("Busy"); return; }
        if (!(undo ? _editHistory.TryPeekUndo(out EditStep step) : _editHistory.TryPeekRedo(out step))) return;
        string name = undo ? "Undo" : "Redo";
        try
        {
            // Comparing many pattern regions takes a while; that goes to the worker too.
            int size = step.Size + (step.Regions is null ? 0
                : 16 * (step.Regions.Length + _smallVoxels.CompressedRegionCount));
            if (size <= ImmediateHistorySize)
                ApplyHistoryStep(undo, PrepareEdit(CaptureEditSource(step.Columns.Keys), step,
                    CaptureCustomShapes(), _customShapeCollision));
            else
            {
                _historyStepBusy = true;
                Task work = ApplyLargeHistoryStepAsync(undo, step);
                _selectionOperationTask = work;
                await work;
                if (_selectionOperationTask == work) _selectionOperationTask = null;
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"{name} failed: {exception}");
            ShowStatus($"{name} failed");
        }
    }

    private async Task ApplyLargeHistoryStepAsync(bool undo, EditStep step)
    {
        _selectionOperationInProgress = true;
        SelectionApplyButton.IsEnabled = false;
        BeginAutosaveBatch();
        try
        {
            long revision = _voxelRevision;
            int generation = _editHistory.Generation;
            // The open step may still record while the worker reads it.
            EditStep target = step.Copy();
            EditSource source = CaptureEditSource(target.Columns.Keys);
            Dictionary<ushort, bool[]> shapes = CaptureCustomShapes();
            PreparedEdit prepared = await Task.Run(() => PrepareEdit(source, target, shapes, _customShapeCollision));
            if (_voxelRevision != revision || _editHistory.Generation != generation) ShowStatus("Stopped");
            else ApplyHistoryStep(undo, prepared);
        }
        finally
        {
            _historyStepBusy = false;
            _selectionOperationInProgress = false;
            SelectionApplyButton.IsEnabled = true;
            EndAutosaveBatch();
        }
    }

    private void ApplyHistoryStep(bool undo, PreparedEdit prepared)
    {
        // What the swap overwrites becomes the step that reverses it.
        var reverse = new EditStep();
        AttachJournal(reverse);
        try
        {
            SwapInEdit(prepared);
            if (undo) _editHistory.TryUndo(reverse, out _);
            else _editHistory.TryRedo(reverse, out _);
        }
        finally
        {
            AttachHistoryJournal();
        }
        // A stroke still held starts a new step with its next write.
        _strokeUndoCaptured = false;
        UpdateAttributesPanel();
        UpdateStats();
        UpdateSelectionInfo();
        UpdateSelectionVisual();
        OpenGlViewport?.InvalidateVisual();
        ShowStatus(undo ? "Undo" : "Redo");
        ScheduleAutosave();
    }

    private void UpdateSelectionAfterLoad()
    {
        if (_selectionA is { } a && !InBounds(a)) _selectionA = null;
        if (_selectionB is { } b && !InBounds(b)) _selectionB = null;
        UpdateSelectionInfo();
        UpdateSelectionVisual();
    }

}
