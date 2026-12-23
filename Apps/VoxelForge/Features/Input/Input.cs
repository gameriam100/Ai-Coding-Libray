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
    private readonly List<MicroCell> _smallPlaceStrokeCells = new();
    private readonly HashSet<MicroCell> _smallPlaceStrokeSet = new();

    private void Effects_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _placeSounds = PlaceSoundsBox.IsChecked == true;
        _breakSounds = BreakSoundsBox.IsChecked == true;
        _particlesEnabled = ParticlesBox.IsChecked == true;
        if (!_particlesEnabled)
        {
            _particles.Clear();
            _particlePool.Clear();
            _particleTimer.Stop();
            _renderBackend.SetParticles(Array.Empty<ParticleInstance>());
            RequestViewportRender();
        }
        SaveUserSettings();
    }
    private void EffectsVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _effectsVolume = EffectsVolumeSlider.Value / 100.0;
        EffectsVolumeValue.Text = $"{Math.Round(_effectsVolume * 100):0}%";
        _positionalAudio?.SetMasterVolume((float)_effectsVolume);
        SaveUserSettings();
    }

    private void UpdateStats()
    {
        if (StatsLabel is not null) StatsLabel.Text = $"{_voxels.Count:N0} blocks";
        if (WorldSizeLabel is not null) WorldSizeLabel.Text = string.Empty;
    }

    private bool IsPointerOverInteractiveMenu(Point viewportPoint)
    {
        if (!_isInteractive || !_interactiveMenuOpen || GuiPanel.Visibility != Visibility.Visible ||
            !GuiPanel.IsVisible || GuiPanel.ActualWidth <= 0 || GuiPanel.ActualHeight <= 0) return false;
        Point panelPoint = OpenGlViewport.TranslatePoint(viewportPoint, GuiPanel);
        return panelPoint.X >= 0 && panelPoint.Y >= 0 &&
               panelPoint.X < GuiPanel.ActualWidth && panelPoint.Y < GuiPanel.ActualHeight;
    }

    private void FocusViewportForPointerInput()
    {
        if (_interactiveMenuOpen) return;
        if (Mouse.Captured is not null && Mouse.Captured != OpenGlViewport) return;
        if (GuiPanel is not null && GuiPanel.Visibility == Visibility.Visible &&
            GuiPanel.IsKeyboardFocusWithin) return;
        OpenGlViewport.Focus();
    }

    private void RawMouseButtonChanged(MouseButton button, bool pressed)
    {
        if (!_isInteractive || _interactiveMenuOpen || !IsActive) return;
        Point center = RendererViewportCenter;
        if (pressed)
            WorldView_MouseDownCore(button, center, nativeInput: true);
        else
            WorldView_MouseUpCore(button, center, nativeInput: true);
    }

    private void RawSelectionDragDelta(double deltaX, double deltaY)
    {
        if (!_isInteractive || _interactiveMenuOpen || _selectionDrag is null) return;
        ApplySelectionHandleDragDelta(new Vector(deltaX, deltaY));
    }

    private void WorldView_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_isInteractive && !_interactiveMenuOpen && _rawMouseInput.IsRegistered)
        {
            e.Handled = true;
            return;
        }
        WorldView_MouseDownCore(e.ChangedButton, e.GetPosition(OpenGlViewport), nativeInput: false);
        e.Handled = true;
    }

    private enum PointerInteractionMode
    {
        AttributePick,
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
        if (button == MouseButton.Right && IsSelectionToolActive() && _selectionPickMode != 0)
            return PointerInteractionMode.SelectionCornerPick;
        if (button == MouseButton.Left && IsSelectionToolActive() &&
            _selectionA is not null && _selectionB is not null)
        {
            selectionHandle = HitSelectionHandle(point);
            if (selectionHandle is not null)
                return PointerInteractionMode.SelectionHandleDrag;
        }
        if ((button == MouseButton.Left || button == MouseButton.Right) && _smallBlocksMode)
            return PointerInteractionMode.SmallBlockEdit;
        if ((button == MouseButton.Left || button == MouseButton.Right) &&
            _connectedBlocks && !_smallBlocksMode && _smallPlaceStrokeCells.Count == 0 &&
            _selectionDrag is null && _selectionPickMode == 0 && hit is not null)
            return PointerInteractionMode.ConnectedGroup;
        return PointerInteractionMode.BrushStroke;
    }

    private void WorldView_MouseDownCore(MouseButton changedButton, Point viewportPoint, bool nativeInput)
    {
        if (!_editorStateInitialized) return;
        bool menuMouseEdit = _isInteractive && _interactiveMenuOpen;
        if (_interactiveMenuOpen && !menuMouseEdit) return;
        if (!menuMouseEdit) ApplyPendingLookBeforePointerAction();

        Point point = _isInteractive && !menuMouseEdit
            ? RendererViewportCenter
            : ToRendererViewportPoint(viewportPoint);
        if (menuMouseEdit && IsPointerOverInteractiveMenu(viewportPoint)) return;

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

        if (menuMouseEdit && !_isPinned && !IsSelectionToolActive())
        {
            if (Mouse.Captured is not null) Mouse.Capture(null);
            CloseInteractiveMenu();
            menuMouseEdit = false;
            point = RendererViewportCenter;
        }
        else if (!menuMouseEdit && !nativeInput)
        {
            FocusViewportForPointerInput();
        }

        _lastMouse = point;
        _lastPreviewPoint = point;

        if (changedButton == MouseButton.Middle)
        {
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

        if (interactionMode == PointerInteractionMode.AttributePick)
            return;
        if (interactionMode == PointerInteractionMode.SelectionHandleDrag)
        {
            if (selectionHandle is not null)
            {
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

        if (!_isInteractive && !_isPinned && GuiPanel.Visibility == Visibility.Visible)
        {
            if (IsSelectionToolActive() && changedButton == MouseButton.Right)
            {
                if (hit is not null) SetSelectionCorner(hit.Cell);
                return;
            }
            EnterInteractiveMode();
            return;
        }

        if (interactionMode == PointerInteractionMode.SmallBlockEdit)
        {
            if (hit?.SmallCell is not { } microHit) return;
            if (changedButton == MouseButton.Left)
            {
                _leftDragging = true;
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
                ApplyConnectedGroup(hit.Cell, changedButton == MouseButton.Left);
            return;
        }

        if (hit is null)
        {
            if (changedButton == MouseButton.Right && !IsSelectionToolActive())
            {
                _rightDragging = true;
                _leftDragging = false;
                _lastSmallPlaceCell = null;
                if (_placeQueue.Count == 0) _placeAccumulator = 0;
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
            _rightDragging = false;
            if (_breakQueue.Count == 0) _breakAccumulator = 0;
            if (!pendingEdits) _strokeUndoCaptured = false;
            _lastEditTick = DateTime.UtcNow;
            if (_brushMode == "Drawing") StartDrawingPlane(hit);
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
            _leftDragging = false;
            if (_placeQueue.Count == 0) _placeAccumulator = 0;
            if (!pendingEdits) _strokeUndoCaptured = false;
            _lastEditTick = DateTime.UtcNow;
            if (_brushMode == "Drawing") StartDrawingPlane(hit);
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
        if (nativeInput || (_isInteractive && !_interactiveMenuOpen && _rawMouseInput.IsRegistered))
            return;
        if (Mouse.Captured != OpenGlViewport)
            Mouse.Capture(OpenGlViewport, CaptureMode.Element);
    }

    private void ReleaseWorldPointerCapture()
    {
        _renderHost.ReleasePointerCapture();
        if (Mouse.Captured == OpenGlViewport) Mouse.Capture(null);
    }

    private void ScheduleOrbitCameraUpdate()
    {
        // High-polling-rate mice can deliver hundreds of move events between
        // display frames. Keep the newest yaw/pitch and apply WPF camera properties
        // once per display interval, after queued input has had a chance to run.
        Interlocked.Exchange(ref _lastOrbitCameraInputTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        _cameraQualityRestoreTimer.Stop();
        _cameraQualityRestoreTimer.Start();
        _orbitCameraUpdatePending = true;
        if (!_orbitCameraUpdateTimer.IsEnabled)
            _orbitCameraUpdateTimer.Start();
    }

    private void FlushOrbitCameraUpdate()
    {
        if (!_orbitCameraUpdatePending) return;
        _orbitCameraUpdateTimer.Stop();
        _orbitCameraUpdatePending = false;
        UpdateCamera();
    }

    private void WorldView_MouseMove(object sender, MouseEventArgs e)
    {
        WorldView_MouseMoveCore(
            e.GetPosition(OpenGlViewport),
            e.LeftButton == MouseButtonState.Pressed,
            e.RightButton == MouseButtonState.Pressed,
            e.MiddleButton == MouseButtonState.Pressed,
            nativeInput: false);
    }

    private void WorldView_MouseMoveCore(Point viewportPoint,
        bool leftButtonPressed, bool rightButtonPressed, bool middleButtonPressed, bool nativeInput)
    {
        if (!_editorStateInitialized) return;
        if (_interactiveMenuOpen && !_isInteractive) return;
        if (_selectionDrag is not null)
        {
            if (_isInteractive && !_interactiveMenuOpen && _rawMouseInput.IsRegistered) return;
            Point now = ToRendererViewportPoint(viewportPoint);
            Vector delta = now - _lastMouse;
            _lastMouse = now;
            ApplySelectionHandleDragDelta(delta);
            return;
        }
        if (_isInteractive && _interactiveMenuOpen)
        {
            if (viewportPoint.X < _rendererViewportLeftDip ||
                viewportPoint.X >= _rendererViewportLeftDip + RendererViewportWidthDip ||
                viewportPoint.Y < 0 || viewportPoint.Y >= RendererViewportHeightDip ||
                IsPointerOverInteractiveMenu(viewportPoint))
                return;
            Point menuPoint = ToRendererViewportPoint(viewportPoint);
            _lastPointerDeltaX = Math.Clamp(menuPoint.X - _lastMouse.X, -120.0, 120.0);
            _lastPointerDeltaY = Math.Clamp(menuPoint.Y - _lastMouse.Y, -120.0, 120.0);
            if (Math.Abs(_lastPointerDeltaX) + Math.Abs(_lastPointerDeltaY) > 0.25)
                _lastPointerMotionTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _lastMouse = menuPoint;
            _lastPreviewPoint = menuPoint;
            if (_leftDragging) HandleBreakMovement(menuPoint);
            else if (_rightDragging) HandlePlaceMovement(menuPoint);
            else UpdatePreview(menuPoint);
            return;
        }

        if (_isInteractive)
        {
            // Raw Input is preferred. When unavailable, standard mouse deltas are
            // forwarded to the same background simulation instead of changing the
            // camera directly inside this WPF event handler.
            if (_rawMouseInput.IsRegistered)
            {
                Point rawInputAim = RendererViewportCenter;
                if (_leftDragging) HandleBreakMovement(rawInputAim);
                else if (_rightDragging) HandlePlaceMovement(rawInputAim);
                else UpdatePreview(rawInputAim, minimumIntervalMilliseconds: 80);
                _lastPreviewPoint = rawInputAim;
                return;
            }
            Point now = ToRendererViewportPoint(viewportPoint);
            double dx = Math.Clamp(now.X - _lastMouse.X, -120.0, 120.0);
            double dy = Math.Clamp(now.Y - _lastMouse.Y, -120.0, 120.0);
            _lastMouse = now;
            if (Math.Abs(dx) + Math.Abs(dy) > 0.01)
            {
                // Standard WPF mouse fallback feeds the same background simulation
                // as Raw Input. No camera or WPF state is changed in this handler.
                _pendingRawMouse.Add(dx, dy);
                Interlocked.Exchange(ref _lastInteractiveInputTimestamp,
                    System.Diagnostics.Stopwatch.GetTimestamp());
            }
            Point fallbackAim = RendererViewportCenter;
            if (_leftDragging) HandleBreakMovement(fallbackAim);
            else if (_rightDragging) HandlePlaceMovement(fallbackAim);
            else UpdatePreview(fallbackAim, minimumIntervalMilliseconds: 80);
            _lastPreviewPoint = fallbackAim;
            return;
        }

        Point point = ToRendererViewportPoint(viewportPoint);
        double pointerDeltaX = Math.Clamp(point.X - _lastMouse.X, -160.0, 160.0);
        double pointerDeltaY = Math.Clamp(point.Y - _lastMouse.Y, -160.0, 160.0);
        if (!_isOrbiting)
        {
            _lastPointerDeltaX = pointerDeltaX;
            _lastPointerDeltaY = pointerDeltaY;
            if (Math.Abs(pointerDeltaX) + Math.Abs(pointerDeltaY) > 0.25)
                _lastPointerMotionTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        if (_isOrbiting && middleButtonPressed)
        {
            double dx = Math.Clamp(point.X - _lastMouse.X, -160.0, 160.0);
            double dy = Math.Clamp(point.Y - _lastMouse.Y, -160.0, 160.0);
            _yaw -= dx * 0.006 * _mouseSensitivity;
            _pitch = Math.Clamp(_pitch + dy * 0.0055 * _mouseSensitivity, -1.48, 1.48);
            ScheduleOrbitCameraUpdate();
        }
        else if (_leftDragging && leftButtonPressed)
        {
            _lastPreviewPoint = point;
        }
        else if (_rightDragging && rightButtonPressed)
        {
            _lastPreviewPoint = point;
        }
        else
        {
            _lastPreviewPoint = point;
            UpdatePreview(point);
        }
        _lastMouse = point;
    
    }

    private void HandleBreakMovement(Point point)
    {
        if (_smallBlocksMode)
        {
            var smallHit = GetHit(point);
            if (smallHit?.SmallCell is not { } micro || _lastSmallBreakCell == micro) return;
            CaptureStrokeUndo();
            ApplySmallBreakAt(micro);
            _lastSmallBreakCell = micro;
            return;
        }
        if (!_strokeActive || _strokeIsPlacement) return;
        _lastPreviewPoint = point;
        var hit = GetHit(point);
        Cell? target = ResolveBreakTarget(point, hit);
        if (target is null) return;
        target = ConstrainStrokeTarget(target.Value);
        target = ApplyVerticalPlayerMovementToStrokeTarget(target.Value);
        AddStrokeSegment(target.Value, placing: false);
    }

    private void HandlePlaceMovement(Point point)
    {
        if (!_rightDragging) return;
        if (_isInteractive && !_interactiveMenuOpen)
            point = RendererViewportCenter;

        if (_smallBlocksMode || _smallPlaceStrokeCells.Count > 0)
        {
            if (!_smallBlocksMode) return;
            _lastPreviewPoint = point;
            var smallHit = GetHit(point);
            if (smallHit?.SmallCell is not { } hitMicro) return;
            MicroCell targetMicro = _brushMode == "Paint" ? hitMicro : ResolveAdjacentMicroCell(smallHit, point, out _);
            if (_lastSmallPlaceCell == targetMicro) return;
            QueueSmallPlacePreview(targetMicro);
            _lastSmallPlaceCell = targetMicro;
            return;
        }

        HitInfo? hit = GetHit(point);
        if (!_strokeActive)
        {
            if (hit is null) return;
            if (_connectedBlocks && !_isInteractive && !_smallBlocksMode &&
                _smallPlaceStrokeCells.Count == 0 && _selectionDrag is null && _selectionPickMode == 0)
            {
                ApplyConnectedGroup(hit.Cell, false);
                _rightDragging = false;
                return;
            }

            if (_brushMode == "Drawing") StartDrawingPlane(hit);
            Cell? initialTarget = ResolvePlaceTarget(point, hit);
            if (initialTarget is null) return;
            BeginVoxelStroke(true, hit, initialTarget.Value, point);
            _editTimer.Start();
            if (!_isInteractive)
                QueueActivePlacementCenters();
            return;
        }

        if (!_strokeIsPlacement) return;
        Cell? target = ResolvePlaceTarget(point, hit);
        if (target is null) return;
        target = ConstrainStrokeTarget(target.Value);

        Cell verticalTarget = ApplyVerticalPlayerMovementToStrokeTarget(target.Value);
        if (_strokeHasVerticalPlayerMotion)
            target = target.Value with { Y = verticalTarget.Y };

        AddStrokeSegment(target.Value, placing: true);
        if (!_isInteractive)
            QueueActivePlacementCenters();
    }

    private void WorldView_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isInteractive && !_interactiveMenuOpen && _rawMouseInput.IsRegistered)
        {
            e.Handled = true;
            return;
        }
        WorldView_MouseUpCore(e.ChangedButton, e.GetPosition(OpenGlViewport), nativeInput: false);
        e.Handled = true;
    }

    private void WorldView_MouseUpCore(MouseButton changedButton, Point viewportPoint, bool nativeInput)
    {
        if (!_editorStateInitialized) {  return; }
        if (changedButton == MouseButton.Right && _rightDragging)
        {
            Point finalPoint = _isInteractive && !_interactiveMenuOpen
                ? RendererViewportCenter
                : ToRendererViewportPoint(viewportPoint);
            HandlePlaceMovement(finalPoint);
        }
        if (changedButton == MouseButton.Left && _selectionDrag is not null)
        {
            EndSelectionHandleDrag();
            if (!nativeInput && (!_isInteractive || _interactiveMenuOpen) && Mouse.Captured == OpenGlViewport)
                Mouse.Capture(null);
            return;
        }
        if (changedButton == MouseButton.Middle)
        {
            _isOrbiting = false;
            FlushOrbitCameraUpdate();
        }
        if (changedButton == MouseButton.Left)
        {
            _leftDragging = false;
            _lastSmallBreakCell = null;
            CommitActiveVoxelStroke();
        }
        if (changedButton == MouseButton.Right)
        {
            _rightDragging = false;
            _lastSmallPlaceCell = null;
            if (_smallBlocksMode || _smallPlaceStrokeCells.Count > 0) CommitSmallPlaceStroke();
            else CommitActiveVoxelStroke();
        }
        if (!nativeInput && !_isOrbiting && !_rightDragging && !_leftDragging &&
            Mouse.Captured == OpenGlViewport)
            Mouse.Capture(null);
        if (!_rightDragging && !_leftDragging)
        {
            if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
            {
                _strokeUndoCaptured = false;
                _drawingAxis = null;
                _editTimer.Stop();
            }
            else
            {
                _lastEditTick = DateTime.UtcNow;
                _editTimer.Start();
            }
            ScheduleAutosave();
        }
        
    
    }

    private void WorldView_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_editorStateInitialized) return;
        FinalizePointerInteractions();
    }

    private void FinalizePointerInteractions(bool preserveDrawingAxis = false)
    {
        if (_selectionDrag is not null)
            EndSelectionHandleDrag();

        if (_rightDragging)
        {
            Point finalPoint = _isInteractive && !_interactiveMenuOpen
                ? RendererViewportCenter
                : _lastPreviewPoint;
            HandlePlaceMovement(finalPoint);
            _rightDragging = false;
            _lastSmallPlaceCell = null;
            if (_smallBlocksMode || _smallPlaceStrokeCells.Count > 0)
                CommitSmallPlaceStroke();
            else
                CommitActiveVoxelStroke();
        }

        if (_leftDragging)
        {
            _leftDragging = false;
            _lastSmallBreakCell = null;
            CommitActiveVoxelStroke();
        }

        if (_smallPlaceStrokeCells.Count > 0)
            CommitSmallPlaceStroke();

        if (_isOrbiting)
        {
            _isOrbiting = false;
            FlushOrbitCameraUpdate();
        }

        if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
        {
            _strokeUndoCaptured = false;
            if (!preserveDrawingAxis) _drawingAxis = null;
            _editTimer.Stop();
        }
        else
        {
            _lastEditTick = DateTime.UtcNow;
            _editTimer.Start();
        }
    }

    private void WorldView_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        WorldView_MouseWheelCore(e.Delta);
        e.Handled = true;
    }

    private void WorldView_MouseWheelCore(double delta)
    {
        if (!_editorStateInitialized) return;
        if (_isInteractive || _interactiveMenuOpen) return;
        _distance = Math.Clamp(_distance * (delta > 0 ? 0.88 : 1.14), 3.5, 500);
        ScheduleOrbitCameraUpdate();
    }

    private void WorldView_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isInteractive && !_rightDragging && !_leftDragging)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
        }
    }


}
