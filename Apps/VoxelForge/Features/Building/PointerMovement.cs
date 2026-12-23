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
        if (_isInteractive && !_interactiveMenuOpen)
        {
            ApplyPendingLookBeforePointerAction();
            RecordFirstPersonBuildActionPose();
        }
        if (_smallBlocksMode)
        {
            var smallHit = GetHit(point);
            if (smallHit?.SmallCell is not { } micro || _lastSmallBreakCell == micro) return;
            CaptureStrokeUndo();
            ApplySmallBreakAt(micro);
            _lastSmallBreakCell = micro;
            return;
        }

        if (UsesHoldRepeat)
        {
            RepeatHeldAction(placing: false);
            return;
        }

        _lastPreviewPoint = point;
        HitInfo? hit = GetHit(point);
        if (!_strokeActive)
        {
            if (hit is null || (hit.IsFloor && _brushMode != "Drawing")) return;
            if (_brushMode == "Drawing") StartDrawingPlane(hit);
            Cell? firstTarget = ResolveBreakTarget(point, hit);
            if (firstTarget is null) return;
            BeginVoxelStroke(false, hit, firstTarget.Value, point);
            _editTimer.Start();
            return;
        }
        if (_strokeIsPlacement) return;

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
        {
            ApplyPendingLookBeforePointerAction();
            RecordFirstPersonBuildActionPose();
        }
        if (_isInteractive && !_interactiveMenuOpen)
            point = RendererViewportCenter;

        if (UsesHoldRepeat)
        {
            RepeatHeldAction(placing: true);
            return;
        }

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
            if (_brushMode == "Drawing") StartDrawingPlane(hit);
            Cell? initialTarget = ResolvePlaceTarget(point, hit);
            if (initialTarget is null) return;
            BeginVoxelStroke(true, hit, initialTarget.Value, point);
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
        PlaceNewStrokeCenters();
    }

}
