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
    private Point ResolveBuildPointerPosition(Point viewportPoint, bool menuMouseEdit) =>
        BuildViewModeRules.UsesCrosshairTarget(_buildViewMode, menuMouseEdit)
            ? RendererViewportCenter
            : ToRendererViewportPoint(viewportPoint);

    private bool IsPointerOverInteractiveMenu(Point viewportPoint)
    {
        if (!_isInteractive || !_interactiveMenuOpen) return false;
        return IsOver(GuiPanel) || IsOver(SidePanel);

        bool IsOver(FrameworkElement panel)
        {
            if (!panel.IsVisible) return false;
            Point p = OpenGlViewport.TranslatePoint(viewportPoint, panel);
            return p.X >= 0 && p.Y >= 0 && p.X < panel.ActualWidth && p.Y < panel.ActualHeight;
        }
    }

    private void FocusViewportForPointerInput(bool restoreGameplayFocus = false)
    {
        if (_interactiveMenuOpen) return;
        if (BuildViewModeRules.ShouldPreservePinnedSpectateMenu(
            _isPinned, _buildViewMode, GuiPanel.Visibility == Visibility.Visible))
            return;
        if (Mouse.Captured is not null && Mouse.Captured != OpenGlViewport)
        {
            if (!restoreGameplayFocus) return;
            Mouse.Capture(null);
        }
        if (!restoreGameplayFocus && GuiPanel is not null &&
            GuiPanel.Visibility == Visibility.Visible &&
            (GuiPanel.IsKeyboardFocusWithin || SidePanel.IsKeyboardFocusWithin))
            return;
        if (restoreGameplayFocus) Keyboard.ClearFocus();
        OpenGlViewport.Focus();
        if (restoreGameplayFocus) Keyboard.Focus(OpenGlViewport);
    }

    private bool IsFirstPersonPointerSourceActive(PointerButtonInputSource source) =>
        BuildModeRules.SupportsFirstPersonInput(_editorMode) &&
        FirstPersonPointerInputRules.IsSourceActive(
            _isInteractive, _interactiveMenuOpen, _rawMouseInput.IsRegistered,
            _renderHost.IsStarted, source);

    private void RawMouseButtonChanged(MouseButton button, bool pressed)
    {
        if (!_isInteractive || _interactiveMenuOpen || !IsActive ||
            !IsFirstPersonPointerSourceActive(PointerButtonInputSource.RawInput)) return;
        Point center = RendererViewportCenter;
        if (pressed)
            RunBuildAction("Click", () => WorldView_MouseDownCore(button, center, nativeInput: true,
                inputSource: PointerButtonInputSource.RawInput));
        else
            RunBuildAction("Release", () => WorldView_MouseUpCore(button, center, nativeInput: true,
                inputSource: PointerButtonInputSource.RawInput));

        RestoreInteractivePointerLockAfterButtonInput();
    }

    private void RestoreInteractivePointerLockAfterButtonInput()
    {
        // Repair the OS clip immediately after the click. A background keep-alive
        // also verifies it after the native event pump has finished processing input.
        if (_isInteractive && !_interactiveMenuOpen && IsActive)
        {
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
            // Apply the final lock after the current WPF/GLFW mouse event has
            // completed; menu capture changes can otherwise immediately undo it.
            QueueInteractivePointerRestore();
        }
    }

    private void RawSelectionDragDelta(double deltaX, double deltaY)
    {
        if (!_isInteractive || _interactiveMenuOpen || _selectionDrag is null) return;
        ApplySelectionHandleDragDelta(new Vector(deltaX, deltaY));
    }

    private void RecordFirstPersonBuildActionPose()
    {
        if (_isInteractive && !_interactiveMenuOpen)
            Interlocked.Exchange(ref _lastBuildActionCameraSequence, _lastAppliedCameraPoseSequence);
    }

    private bool TryAcceptPointerButtonTransition(
        MouseButton button, bool pressed, PointerButtonInputSource source)
    {
        PointerButtonKind? mapped = button switch
        {
            MouseButton.Left => PointerButtonKind.Left,
            MouseButton.Right => PointerButtonKind.Right,
            MouseButton.Middle => PointerButtonKind.Middle,
            _ => null
        };
        return mapped.HasValue && _pointerButtonEventGate.TryAccept(mapped.Value, pressed, source);
    }

    private void WorldView_MouseDown(object sender, MouseButtonEventArgs e)
    {
        bool preservePinnedMenu = BuildViewModeRules.ShouldPreservePinnedSpectateMenu(
            _isPinned, _buildViewMode, GuiPanel.Visibility == Visibility.Visible);
        try
        {
            if (!IsFirstPersonPointerSourceActive(PointerButtonInputSource.Wpf))
            {
                e.Handled = true;
                return;
            }
            RunBuildAction("Click", () => WorldView_MouseDownCore(e.ChangedButton, e.GetPosition(OpenGlViewport),
                nativeInput: false, inputSource: PointerButtonInputSource.Wpf));
            RestoreInteractivePointerLockAfterButtonInput();
            e.Handled = true;
        }
        finally
        {
            RestorePinnedSpectateMenuAfterViewportInput(preservePinnedMenu);
        }
    }

    private void RestorePinnedSpectateMenuAfterViewportInput(bool preservePinnedMenu)
    {
        if (!preservePinnedMenu ||
            !BuildViewModeRules.ShouldPreservePinnedSpectateMenu(_isPinned, _buildViewMode, menuVisible: true) ||
            GuiPanel.Visibility == Visibility.Visible)
            return;

        GuiPanel.Visibility = Visibility.Visible;
        UpdateNativeRendererBounds();
        UpdateViewportHudVisibility();
        RequestViewportRender();
    }

    private enum PointerInteractionMode
    {
        AttributePick,
        SelectionIdle,
        SelectionHandleDrag,
        SelectionCornerPick,
        SmallBlockEdit,
        ConnectedGroup,
        BrushStroke
    }

    private PointerInteractionMode ResolvePointerInteractionMode(
        MouseButton button, Point point, HitInfo? hit, out SelectionHandleHit? selectionHandle)
    {
        selectionHandle = null;
        if (_activeTab == "attributes")
            return PointerInteractionMode.AttributePick;
        if (_selectionDrag is not null)
            return PointerInteractionMode.SelectionHandleDrag;

        // Selection is an exclusive build mode: right-click sets region corners,
        // left-click is reserved for dragging existing handles, and all other
        // clicks are ignored rather than falling through to block editing.
        if (IsSelectionToolActive())
        {
            if (button == MouseButton.Right)
                return PointerInteractionMode.SelectionCornerPick;
            if (button == MouseButton.Left && _selectionA is not null && _selectionB is not null)
            {
                selectionHandle = HitSelectionHandle(point);
                if (selectionHandle is not null)
                    return PointerInteractionMode.SelectionHandleDrag;
            }
            return PointerInteractionMode.SelectionIdle;
        }

        // The dedicated Connected Blocks editor mode always targets full-size
        // voxels, even when the legacy small-block preference is enabled.
        if ((button == MouseButton.Left || button == MouseButton.Right) &&
            IsConnectedBlockTarget(hit) && _smallPlaceStrokeCells.Count == 0 &&
            _selectionDrag is null)
            return PointerInteractionMode.ConnectedGroup;
        if ((button == MouseButton.Left || button == MouseButton.Right) &&
            _smallBlocksMode && !BuildModeRules.IsConnectedBlocksMode(_editorMode))
            return PointerInteractionMode.SmallBlockEdit;
        return BuildModeRules.SupportsFirstPersonInput(_editorMode)
            ? PointerInteractionMode.BrushStroke
            : PointerInteractionMode.SelectionIdle;
    }

    private void WorldView_MouseDownCore(MouseButton changedButton, Point viewportPoint, bool nativeInput,
        PointerButtonInputSource inputSource = PointerButtonInputSource.Wpf)
    {
        if (!_editorStateInitialized) return;
        bool menuMouseEdit = _isInteractive && _interactiveMenuOpen;
        if (_interactiveMenuOpen && !menuMouseEdit) return;
        Point point = ResolveBuildPointerPosition(viewportPoint, menuMouseEdit);
        if (menuMouseEdit && IsPointerOverInteractiveMenu(viewportPoint)) return;
        // Unpinned editor click: go straight to first person before any button bookkeeping,
        // so a missed earlier release cannot swallow the click.
        if (!Demo7EngineMode.Active && BuildViewModeRules.ShouldEnterFirstPersonFromViewportClick(
            _isPinned, _buildViewMode, menuMouseEdit, GuiPanel.Visibility == Visibility.Visible))
        {
            if (menuMouseEdit) CloseInteractiveMenu();
            else EnterInteractiveMode();
            EngageFirstPersonAfterClick();
            return;
        }
        if (!TryAcceptPointerButtonTransition(changedButton, pressed: true, inputSource)) return;
        if (!menuMouseEdit) ApplyPendingLookBeforePointerAction();
        if (changedButton is MouseButton.Left or MouseButton.Right)
            RecordFirstPersonBuildActionPose();

        // Demo 7 owns the authoritative voxel world and edit ray. Do not route
        // these clicks through the retired WPF hit-test, stroke queue, or RLE store.
        if (Demo7EngineMode.Active)
        {
            if (!menuMouseEdit && !nativeInput)
                FocusViewportForPointerInput();

            _lastMouse = point;
            _lastPreviewPoint = point;
            if (changedButton is MouseButton.Left or MouseButton.Right)
            {
                HandleDemo7BlockEdit(changedButton, point);
            }
            else if (changedButton == MouseButton.Middle)
            {
                PickDemo7Block(point);
                if (!_isInteractive)
                {
                    _isOrbiting = true;
                    CaptureWorldPointer(nativeInput);
                }
            }
            return;
        }

        CaptureWorldPointer(nativeInput);

        if (_activeTab == "attributes")
        {
            if (_attributePickMode && changedButton == MouseButton.Left)
            {
                HitInfo? attributeHit = GetHit(point);
                if (attributeHit is not null && _voxels.ContainsKey(attributeHit.Cell))
                {
                    if (Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift))
                    {
                        if (!_attributeSelectedBlocks.Add(attributeHit.Cell))
                            _attributeSelectedBlocks.Remove(attributeHit.Cell);
                    }
                    else
                    {
                        _attributeSelectedBlocks.Clear();
                        _attributeSelectedBlocks.Add(attributeHit.Cell);
                    }
                    UpdateAttributesPanel();
                    UpdateSelectionVisual();
                    ShowStatus($"{_attributeSelectedBlocks.Count:N0} block(s) selected for attributes.");
                }
            }
            return;
        }

        if (!menuMouseEdit && !nativeInput)
        {
            FocusViewportForPointerInput();
        }

        // Closing the gameplay menu can release capture during this same click.
        // Reacquire it so the matching button-up still reaches the viewport.
        if (!nativeInput && Mouse.Captured != OpenGlViewport)
            CaptureWorldPointer(nativeInput);

        _lastMouse = point;
        _lastPreviewPoint = point;

        if (changedButton == MouseButton.Middle)
        {
            if (IsSelectionToolActive()) return;
            var pickHit = GetHit(point);
            BlockDefinition? picked = null;
            if (pickHit?.SmallCell is { } pickedMicro &&
                _smallVoxels.TryGetValue(pickedMicro, out ushort smallPicked))
                picked = _materials.GetBlock(smallPicked);
            else if (pickHit is not null && _voxels.TryGetValue(pickHit.Cell, out var largePicked))
                picked = largePicked;
            if (picked is not null)
            {
                SelectBlock(picked.Id);
                ShowStatus($"Picked {picked.Name}.");
            }
            if (!_isInteractive)
            {
                _isOrbiting = true;
                CaptureWorldPointer(nativeInput);
            }
            return;
        }

        HitInfo? hit = GetHit(point);
        PointerInteractionMode interactionMode =
            ResolvePointerInteractionMode(changedButton, point, hit, out SelectionHandleHit? selectionHandle);

        if (interactionMode is PointerInteractionMode.AttributePick or PointerInteractionMode.SelectionIdle)
            return;
        if (interactionMode == PointerInteractionMode.SelectionHandleDrag)
        {
            if (selectionHandle is not null)
            {
                BeginPointerAutosaveBatch();
                BeginSelectionHandleDrag(selectionHandle, point);
                CaptureWorldPointer(nativeInput);
            }
            return;
        }
        if (interactionMode == PointerInteractionMode.SelectionCornerPick)
        {
            if (changedButton == MouseButton.Right && hit is not null)
                SetSelectionCorner(hit.Cell);
            return;
        }

        if (interactionMode == PointerInteractionMode.SmallBlockEdit)
        {
            if (hit?.SmallCell is not { } microHit) return;
            if (changedButton == MouseButton.Left)
            {
                _leftDragging = true;
                BeginPointerAutosaveBatch();
                _rightDragging = false;
                _lastSmallBreakCell = null;
                _strokeUndoCaptured = false;
                CaptureStrokeUndo();
                ApplySmallBreakAt(microHit);
                _lastSmallBreakCell = microHit;
                CaptureWorldPointer(nativeInput);
                return;
            }
            if (changedButton == MouseButton.Right)
            {
                _rightDragging = true;
                BeginPointerAutosaveBatch();
                _leftDragging = false;
                _lastSmallPlaceCell = null;
                _strokeUndoCaptured = false;
                _smallPlaceStrokeCells.Clear();
                _smallPlaceStrokeSet.Clear();
                MicroCell target = _brushMode == "Paint"
                    ? microHit
                    : ResolveAdjacentMicroCell(hit, point, out _);
                QueueSmallPlacePreview(target);
                _lastSmallPlaceCell = target;
                _editTimer.Start();
                CaptureWorldPointer(nativeInput);
                return;
            }
            return;
        }

        if (interactionMode == PointerInteractionMode.ConnectedGroup)
        {
            if (hit is not null)
                _connectedActionTask = ApplyConnectedGroup(hit.Cell, changedButton == MouseButton.Left);
            return;
        }

        if (hit is null)
        {
            if (!IsSelectionToolActive() && changedButton == MouseButton.Right)
            {
                _rightDragging = true;
                BeginPointerAutosaveBatch();
                _leftDragging = false;
                _lastSmallPlaceCell = null;
                if (_breakQueue.Count == 0) _strokeUndoCaptured = false;
                CaptureWorldPointer(nativeInput);
            }
            else if (!IsSelectionToolActive() && changedButton == MouseButton.Left)
            {
                _leftDragging = true;
                BeginPointerAutosaveBatch();
                _rightDragging = false;
                _lastSmallBreakCell = null;
                if (_placeQueue.Count == 0 && _breakQueue.Count == 0) _strokeUndoCaptured = false;
                _lastEditTick = DateTime.UtcNow;
                _editTimer.Start();
                CaptureWorldPointer(nativeInput);
            }
            return;
        }

        if (changedButton == MouseButton.Left)
        {
            bool pendingEdits = _placeQueue.Count > 0 || _breakQueue.Count > 0;
            _leftDragging = true;
            BeginPointerAutosaveBatch();
            _rightDragging = false;
            if (!pendingEdits) _strokeUndoCaptured = false;
            _lastEditTick = DateTime.UtcNow;
            if (hit.IsFloor && _brushMode != "Drawing")
            {
                _editTimer.Start();
                CaptureWorldPointer(nativeInput);
                return;
            }
            if (_brushMode == "Drawing") StartDrawingPlane(hit, point);
            Cell? target = ResolveBreakTarget(point, hit);
            if (target is not null)
            {
                BeginVoxelStroke(false, hit, target.Value, point);
                _editTimer.Start();
            }
            CaptureWorldPointer(nativeInput);
        }
        else if (changedButton == MouseButton.Right)
        {
            bool pendingEdits = _placeQueue.Count > 0 || _breakQueue.Count > 0;
            _rightDragging = true;
            BeginPointerAutosaveBatch();
            _leftDragging = false;
            if (!pendingEdits) _strokeUndoCaptured = false;
            _lastEditTick = DateTime.UtcNow;
            if (_brushMode == "Drawing") StartDrawingPlane(hit, point);
            Cell? target = ResolvePlaceTarget(point, hit);
            if (target is not null)
            {
                BeginVoxelStroke(true, hit, target.Value, point);
                _editTimer.Start();
            }
            else
            {
                ShowStatus("No block face is in reach. Move closer or check the camera and build area.");
            }
            CaptureWorldPointer(nativeInput);
        }
    }

    private void QueueSmallPlacePreview(MicroCell target)
    {
        if (InMicroBounds(target) && _smallPlaceStrokeSet.Add(target))
        {
            _smallPlaceStrokeCells.Add(target);
            UpdateSmallPlaceStrokePreview();
        }
    }

    private void CommitSmallPlaceStroke()
    {
        if (_smallPlaceStrokeCells.Count == 0)
        {
            _smallPlaceStrokeSet.Clear();
            _smallPlacePreviewRefreshPending = false;
            _lastSmallPlacePreviewBuildTimestamp = 0;
            _lastPreviewSignature = null;
            UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
            return;
        }

        MicroCell[] pending = _smallPlaceStrokeCells.ToArray();
        _smallPlaceStrokeCells.Clear();
        _smallPlaceStrokeSet.Clear();
        _smallPlacePreviewRefreshPending = false;
        _lastSmallPlacePreviewBuildTimestamp = 0;
        _lastPreviewSignature = null;
        var touched = new List<MicroCell>();
        var changedParents = new HashSet<Cell>();

        foreach (MicroCell target in pending)
        {
            if (!InMicroBounds(target)) continue;
            Cell parent = ToBlockCell(target);
            bool expandingLargeBlock = _voxels.ContainsKey(parent);
            bool alreadySelected = _smallVoxels.TryGetValue(target, out ushort existing) &&
                existing == _materials.GetId(SelectedBlock);
            if (!expandingLargeBlock && alreadySelected) continue;
            if (IsPlayerIntersectingMicroCell(target))
            {
                ShowStatus("Cannot place a small block inside the player.");
                continue;
            }

            if (!_strokeUndoCaptured) CaptureStrokeUndo();
            if (expandingLargeBlock)
            {
                touched.AddRange(ExpandBlockToMicroCells(parent));
                changedParents.Add(parent);
            }
            if (SetSmallVoxel(target, SelectedBlock))
            {
                touched.Add(target);
                changedParents.Add(parent);
            }
        }

        if (touched.Count == 0)
        {
            UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
            return;
        }
        RefreshChunksForMicroCells(touched);
        EmitEditFeedback(changedParents, placing: true);
        ScheduleAutosave();
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void CaptureWorldPointer(bool nativeInput)
    {
        if (nativeInput || (_isInteractive && !_interactiveMenuOpen && _renderHost.IsStarted))
            return;
        if (Mouse.Captured != OpenGlViewport)
            Mouse.Capture(OpenGlViewport, CaptureMode.Element);
    }

    private void ReleaseWorldPointerCapture()
    {
        if (Mouse.Captured == OpenGlViewport) Mouse.Capture(null);
    }

}
