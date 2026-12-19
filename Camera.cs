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
    private void UpdateCamera(bool updateVisibility = true, bool refreshSelectionOverlay = true, bool invalidateViewport = true)
    {
        long started = _benchmarkRunning ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try { UpdateCameraCore(updateVisibility, refreshSelectionOverlay, invalidateViewport); }
        finally
        {
            if (started > 0)
                _performancePhases.RecordCameraUpdate((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }
    }

    private void UpdateCameraCore(bool updateVisibility, bool refreshSelectionOverlay, bool invalidateViewport)
    {
        if (OpenGlViewport is null || OpenGlViewport.ActualWidth <= 0) return;
        if (_twoDMode && !_isInteractive)
        {
            var camera = _orthographicCamera ??= new OrthographicCamera();
            double size = Math.Max(64.0, _renderDistanceBlocks * 2.0);
            // Snap the current orbit heading to the nearest of the six cardinal axes.
            // Pitch is included so looking steeply up/down selects the top/bottom view.
            Vector3D facing = new Vector3D(
                -Math.Sin(_yaw) * Math.Cos(_pitch),
                -Math.Sin(_pitch),
                -Math.Cos(_yaw) * Math.Cos(_pitch));
            double ax = Math.Abs(facing.X), ay = Math.Abs(facing.Y), az = Math.Abs(facing.Z);
            Vector3D direction;
            if (ay >= ax && ay >= az) direction = new Vector3D(0, Math.Sign(facing.Y == 0 ? -1 : facing.Y), 0);
            else if (ax >= az) direction = new Vector3D(Math.Sign(facing.X), 0, 0);
            else direction = new Vector3D(0, 0, Math.Sign(facing.Z));
            var center = new Point3D(_focus.X, WorldHeight / 2.0, _focus.Z);
            camera.Position = center - direction * size;
            camera.LookDirection = direction * size;
            camera.UpDirection = Math.Abs(direction.Y) > 0.5
                ? new Vector3D(0, 0, direction.Y > 0 ? -1 : 1)
                : new Vector3D(0, 1, 0);
            camera.Width = Math.Max(64.0, _renderDistanceBlocks * 2.0);
            camera.NearPlaneDistance = 0.1;
            camera.FarPlaneDistance = 20000;
            if (refreshSelectionOverlay) RefreshSelectionOverlayAfterCameraChange();
            if (updateVisibility) UpdateChunkVisibility();
            if (invalidateViewport) OpenGlViewport?.InvalidateVisual();
            return;
        }

        var perspectiveCamera = _perspectiveCamera ??= new PerspectiveCamera();
        perspectiveCamera.FieldOfView = _fieldOfView;
        perspectiveCamera.NearPlaneDistance = 0.1;

        if (_isInteractive)
        {
            double cp = Math.Cos(_pitch);
            var look = new Vector3D(-Math.Sin(_yaw) * cp, Math.Sin(_pitch), -Math.Cos(_yaw) * cp);
            look.Normalize();
            perspectiveCamera.UpDirection = GetStableCameraUp(look);
            perspectiveCamera.Position = _cameraEye;
            perspectiveCamera.LookDirection = look;
            // Keep the floor horizon beyond the chunk render range. Chunk visibility
            // is still bounded independently by _renderDistanceBlocks.
            perspectiveCamera.FarPlaneDistance = Math.Max(512, _renderDistanceBlocks * 2.5);
            if (refreshSelectionOverlay) RefreshSelectionOverlayAfterCameraChange();
            if (updateVisibility) UpdateChunkVisibility();
            if (invalidateViewport) OpenGlViewport?.InvalidateVisual();
            return;
        }

        double c = Math.Cos(_pitch);
        var position = new Point3D(
            _focus.X + _distance * Math.Sin(_yaw) * c,
            _focus.Y + _distance * Math.Sin(_pitch),
            _focus.Z + _distance * Math.Cos(_yaw) * c);
        Vector3D orbitLook = _focus - position;
        perspectiveCamera.UpDirection = GetStableCameraUp(orbitLook);
        perspectiveCamera.Position = position;
        perspectiveCamera.LookDirection = orbitLook;
        perspectiveCamera.FarPlaneDistance = Math.Max(512, _distance + _renderDistanceBlocks * 2.5);
        if (refreshSelectionOverlay) RefreshSelectionOverlayAfterCameraChange();
        if (updateVisibility) UpdateChunkVisibility();
        if (invalidateViewport) OpenGlViewport?.InvalidateVisual();
    }

    private void RefreshSelectionOverlayAfterCameraChange()
    {
        if (_selectionVisible && _selectionA is not null && _selectionB is not null && IsSelectionToolActive())
            UpdateSelectionVisual();
    }

    private Vector3D GetStableCameraUp(Vector3D lookDirection)
    {
        if (lookDirection.LengthSquared < 1e-10) return new Vector3D(0, 1, 0);
        lookDirection.Normalize();
        Vector3D worldUp = new(0, 1, 0);
        if (Math.Abs(Vector3D.DotProduct(lookDirection, worldUp)) < 0.985) return worldUp;
        Vector3D headingUp = new(-Math.Sin(_yaw), 0, -Math.Cos(_yaw));
        if (headingUp.LengthSquared < 1e-10) headingUp = new Vector3D(0, 0, -1);
        headingUp.Normalize();
        return headingUp;
    }

    private Point3D GetBuildFocusPoint()
    {
        if (_voxels.Count == 0 && _smallVoxels.Count == 0) return new Point3D(0, 2, 0);
        long minX = long.MaxValue, minY = long.MaxValue, minZ = long.MaxValue;
        long maxX = long.MinValue, maxY = long.MinValue, maxZ = long.MinValue;
        foreach (Cell cell in _voxels.Keys)
        {
            minX = Math.Min(minX, cell.X); maxX = Math.Max(maxX, cell.X);
            minY = Math.Min(minY, cell.Y); maxY = Math.Max(maxY, cell.Y);
            minZ = Math.Min(minZ, cell.Z); maxZ = Math.Max(maxZ, cell.Z);
        }
        foreach (MicroCell micro in _smallVoxels.Keys)
        {
            Cell cell = ToBlockCell(micro);
            minX = Math.Min(minX, cell.X); maxX = Math.Max(maxX, cell.X);
            minY = Math.Min(minY, cell.Y); maxY = Math.Max(maxY, cell.Y);
            minZ = Math.Min(minZ, cell.Z); maxZ = Math.Max(maxZ, cell.Z);
        }
        return new Point3D((minX + maxX + 1) * 0.5, Math.Clamp((minY + maxY + 1) * 0.5, 1, WorldHeight - 1), (minZ + maxZ + 1) * 0.5);
    }

    private void ResetCamera()
    {
        _focus = GetBuildFocusPoint();
        _yaw = 0.78;
        _pitch = 0.48;
        _distance = 25;
        _cameraEye = new Point3D(_focus.X, Math.Max(7, _focus.Y + 5), _focus.Z + 18);
        // In editor/orbit mode the next E-key transition must capture the actual
        // current editor camera. Marking this default player pose as valid caused
        // the first inventory/play transition to jump to this unrelated position.
        _hasInteractiveCameraPose = _isInteractive;
        UpdateCamera();
    }

    private void EnterInteractiveMode()
    {
        if (_twoDMode) return;
        // The interactive pose is independent from the orbit/editor camera. Entering
        // play mode captures it once; opening the inventory never swaps camera types.
        if (!_hasInteractiveCameraPose && CurrentCamera is PerspectiveCamera current)
        {
            _cameraEye = current.Position;
            Vector3D look = current.LookDirection;
            if (look.LengthSquared > 1e-10)
            {
                look.Normalize();
                _yaw = Math.Atan2(-look.X, -look.Z);
                _pitch = Math.Asin(Math.Clamp(look.Y, -1, 1));
            }
        }
        ClampCameraToWorld();
        _hasInteractiveCameraPose = true;
        _isInteractive = true;
        _interactiveMenuOpen = false;
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        _pressedKeys.Clear();
        GuiPanel.Visibility = Visibility.Collapsed;
        AimCrosshair.Visibility = Visibility.Visible;
        InteractiveHint.Visibility = Visibility.Visible;
        OpenGlViewport.Cursor = Cursors.None;
        Mouse.OverrideCursor = Cursors.None;
        OpenGlViewport.Focus();
        Mouse.Capture(OpenGlViewport, CaptureMode.Element);
        _lastMouse = Mouse.GetPosition(OpenGlViewport);
        UpdateCursorClip();
        UpdateCamera();
        StartMovementFrames();
    }

    private void CaptureCurrentInteractiveCameraPose()
    {
        if (_perspectiveCamera is null) return;
        _cameraEye = _perspectiveCamera.Position;
        Vector3D look = _perspectiveCamera.LookDirection;
        if (look.LengthSquared <= 1e-10) return;
        look.Normalize();
        _yaw = Math.Atan2(-look.X, -look.Z);
        _pitch = Math.Asin(Math.Clamp(look.Y, -1, 1));
        _hasInteractiveCameraPose = true;
    }

    private void CancelActiveEditStroke()
    {
        _leftDragging = false;
        _rightDragging = false;
        _lastSmallBreakCell = null;
        _lastSmallPlaceCell = null;
        _placeQueue.Clear();
        _placeQueueSet.Clear();
        _breakQueue.Clear();
        _breakQueueSet.Clear();
        if (_pendingRenderCells.Count > 0)
        {
            var alreadyApplied = _pendingRenderCells.ToArray();
            _pendingRenderCells.Clear();
            RefreshChunksForCells(alreadyApplied, immediateBuild: true);
        }
        _placeAccumulator = 0;
        _breakAccumulator = 0;
        _strokeUndoCaptured = false;
        _drawingAxis = null;
        ClearVoxelStrokeState(clearGeometry: true);
        _editTimer.Stop();
        if (Mouse.Captured == OpenGlViewport) Mouse.Capture(null);
    }

    private void OpenInteractiveMenu()
    {
        if (!_isInteractive || _interactiveMenuOpen) return;
        var finalMotion = StopMovementFrames(retainLatestCamera: true);
        if (finalMotion is PlayerMotionSnapshot latestMotion)
        {
            _cameraEye = latestMotion.Eye;
            _yaw = latestMotion.Yaw;
            _pitch = latestMotion.Pitch;
            UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        }
        CaptureCurrentInteractiveCameraPose();
        CancelActiveEditStroke();
        _interactiveMenuOpen = true;
        _pressedKeys.Clear();
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        GuiPanel.Visibility = Visibility.Visible;
        AimCrosshair.Visibility = Visibility.Collapsed;
        InteractiveHint.Visibility = Visibility.Collapsed;
        OpenGlViewport.Cursor = Cursors.Arrow;
        Mouse.OverrideCursor = null;
        ReleaseCursorClip();
        if (Mouse.Captured == OpenGlViewport) Mouse.Capture(null);
        // Deliberately do not call UpdateCamera: the first-person pose remains live
        // behind the inventory and cannot jump to the orbit camera.
        OpenGlViewport.InvalidateVisual();
    }

    private void CloseInteractiveMenu()
    {
        if (!_isInteractive || !_interactiveMenuOpen) return;
        _interactiveMenuOpen = false;
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        GuiPanel.Visibility = Visibility.Collapsed;
        AimCrosshair.Visibility = Visibility.Visible;
        InteractiveHint.Visibility = Visibility.Visible;
        OpenGlViewport.Cursor = Cursors.None;
        Mouse.OverrideCursor = Cursors.None;
        OpenGlViewport.Focus();
        Mouse.Capture(OpenGlViewport, CaptureMode.Element);
        _lastMouse = Mouse.GetPosition(OpenGlViewport);
        UpdateCursorClip();
        StartMovementFrames();
        // Camera coordinates are unchanged; this refresh only reapplies the same pose.
        UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: true);
    }

    private void ExitInteractiveMode()
    {
        _isInteractive = false;
        _interactiveMenuOpen = false;
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        StopMovementFrames();
        _pressedKeys.Clear();
        _selectionDrag = null;
        _selectionDragTotal = new Vector();
        GuiPanel.Visibility = Visibility.Visible;
        AimCrosshair.Visibility = Visibility.Collapsed;
        InteractiveHint.Visibility = Visibility.Collapsed;
        OpenGlViewport.Cursor = Cursors.Arrow;
        Mouse.OverrideCursor = null;
        ReleaseCursorClip();
        if (Mouse.Captured == OpenGlViewport) Mouse.Capture(null);
        UpdateCamera();
        UpdatePreview(_lastPreviewPoint);
    }

    private void StartMovementFrames()
    {
        if (_movementTimerRunning || !_isInteractive || _interactiveMenuOpen) return;
        _lastMovementTimestamp = 0;
        _movementTimerRunning = true;

        var cts = new CancellationTokenSource();
        _playerSimulationCts = cts;
        int revision = Interlocked.Increment(ref _playerSimulationRevision);
        _playerSnapshotMailbox.SetRevision(revision, clearPending: true);
        Point3D initialEye = _cameraEye;
        double initialYaw = _yaw, initialPitch = _pitch;
        _playerSimulationTask = Task.Run(() => _playerSimulation.RunAsync(
            revision, initialEye, initialYaw, initialPitch, cts.Token));
        RequestViewportRender();
    }

    private PlayerMotionSnapshot? StopMovementFrames(bool retainLatestCamera = false)
    {
        if (!_movementTimerRunning) return null;
        _movementTimerRunning = false;
        int newRevision = Interlocked.Increment(ref _playerSimulationRevision);
        _playerSnapshotMailbox.SetRevision(newRevision, clearPending: false);
        int stoppedRevision = newRevision - 1;
        var simulationCts = _playerSimulationCts;
        var simulationTask = _playerSimulationTask;
        _playerSimulationCts = null;
        _playerSimulationTask = null;
        if (simulationCts is not null)
        {
            simulationCts.Cancel();
            if (simulationTask is not null)
            {
                // The loop is waiting on a cancellable PeriodicTimer. Give it a brief
                // chance to finish so menu opening can retain its final camera snapshot.
                try { simulationTask.Wait(TimeSpan.FromMilliseconds(25)); } catch (AggregateException) { }
                _ = simulationTask.ContinueWith(_ => simulationCts.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else simulationCts.Dispose();
        }
        PlayerMotionSnapshot? snapshot = _playerSnapshotMailbox.TakeLatest();
        _lastMovementTimestamp = 0;
        return retainLatestCamera && snapshot is PlayerMotionSnapshot latest &&
            latest.Revision == stoppedRevision ? latest : null;
    }

    private void ApplyLatestPlayerMotionSnapshot()
    {
        if (!_movementTimerRunning) return;
        PlayerMotionSnapshot? snapshot = _playerSnapshotMailbox.TakeLatest();
        if (snapshot is not PlayerMotionSnapshot latest ||
            latest.Revision != Volatile.Read(ref _playerSimulationRevision)) return;

        _cameraEye = latest.Eye;
        _yaw = latest.Yaw;
        _pitch = latest.Pitch;
        UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        int streamChunkX = (int)Math.Floor(_cameraEye.X / RenderChunkSize);
        int streamChunkY = (int)Math.Floor(_cameraEye.Y / RenderChunkSize);
        int streamChunkZ = (int)Math.Floor(_cameraEye.Z / RenderChunkSize);
        if (streamChunkX != _lastStreamCameraChunkX || streamChunkY != _lastStreamCameraChunkY || streamChunkZ != _lastStreamCameraChunkZ)
        {
            _chunkBuildQueueDirty = true;
            UpdateChunkVisibility();
        }

        // Pointer movement is handled by WorldView_MouseMove. Only re-test the
        // center ray when the camera actually moved while a stroke is held.
        Point aim = new(OpenGlViewport.ActualWidth / 2, OpenGlViewport.ActualHeight / 2);
        _lastPreviewPoint = aim;
        if (_leftDragging) HandleBreakMovement(aim);
        else if (_rightDragging) HandlePlaceMovement(aim);
        else UpdatePreview(aim, minimumIntervalMilliseconds: 80);
    }

    private Point3D MoveCameraForSimulation(Point3D eye, Vector3D delta)
    {
        MoveCameraWithCollisionSimulation(ref eye, delta);
        return eye;
    }

    private void UpdateCursorClip()
    {
        if (!_isInteractive || _interactiveMenuOpen || !IsActive || !OpenGlViewport.IsVisible ||
            OpenGlViewport.ActualWidth <= 1 || OpenGlViewport.ActualHeight <= 1)
        {
            ReleaseCursorClip();
            return;
        }

        try
        {
            Point topLeft = OpenGlViewport.PointToScreen(new Point(0, 0));
            Point bottomRight = OpenGlViewport.PointToScreen(
                new Point(OpenGlViewport.ActualWidth, OpenGlViewport.ActualHeight));
            var rect = new NativeRect
            {
                Left = (int)Math.Floor(topLeft.X),
                Top = (int)Math.Floor(topLeft.Y),
                Right = (int)Math.Ceiling(bottomRight.X),
                Bottom = (int)Math.Ceiling(bottomRight.Y)
            };
            if (rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                if (ClipCursor(ref rect)) _cursorClipped = true;
                else ReleaseCursorClip();
            }
        }
        catch (InvalidOperationException)
        {
            ReleaseCursorClip();
        }
    }

    private void ReleaseCursorClip()
    {
        if (!_cursorClipped) return;
        ReleaseClipCursor(IntPtr.Zero);
        _cursorClipped = false;
    }

    private void InitializeRawMouseInput()
    {
        if (!_rawMouseInput.Initialize())
            ShowStatus($"Raw mouse input unavailable (Win32 error {_rawMouseInput.LastErrorCode}); using standard mouse input.");
    }

    private bool ConsumePendingRawLook()
    {
        (double rawDx, double rawDy) = _pendingRawMouse.Consume();
        if (Math.Abs(rawDx) + Math.Abs(rawDy) <= 0.001) return false;

        // Match the HTML pointer-lock path exactly: 100% sensitivity is 0.15 degrees
        // per unadjusted relative mouse count. Raw Input counts are device-relative,
        // so no WPF-DIP or display-DPI conversion is applied.
        // Match Minecraft Java's sensitivity curve: f=(s*0.6)+0.2; gain=f^3*8.
        // Minecraft's displayed percentage is normalized setting × 200; 100% is s=0.5.
        double curve = _mouseSensitivity * 0.6 + 0.2;
        double minecraftGain = curve * curve * curve * 8.0;
        const double radiansPerCount = HtmlMouseDegreesPerRawCount * Math.PI / 180.0;
        double lookGain = radiansPerCount * minecraftGain;
        _yaw -= rawDx * lookGain;
        _pitch = Math.Clamp(_pitch - rawDy * lookGain,
            -Math.PI / 2 + 0.01, Math.PI / 2 - 0.01);
        return true;
    }

    private void ApplyPendingLookBeforePointerAction()
    {
        if (!_isInteractive || _interactiveMenuOpen || !_rawMouseInput.IsRegistered || _movementTimerRunning) return;
        if (!ConsumePendingRawLook()) return;
        UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: true);
    }

    private void PollMovementKeys()
    {
        if (!IsActive || !_isInteractive || _interactiveMenuOpen)
        {
            _pressedKeys.Clear();
            return;
        }

        SetPolledKey(Key.W, 0x57);
        SetPolledKey(Key.A, 0x41);
        SetPolledKey(Key.S, 0x53);
        SetPolledKey(Key.D, 0x44);
        SetPolledKey(Key.Space, 0x20);
        SetPolledKey(Key.LeftShift, 0xA0);
        SetPolledKey(Key.RightShift, 0xA1);
        SetPolledKey(Key.LeftCtrl, 0xA2);
        SetPolledKey(Key.RightCtrl, 0xA3);
    }

    private void SetPolledKey(Key key, int virtualKey)
    {
        if (IsVirtualKeyDown(virtualKey))
        {
            _pressedKeys.Add(key);
            Interlocked.Exchange(ref _lastInteractiveInputTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        }
        else _pressedKeys.Remove(key);
    }

}
