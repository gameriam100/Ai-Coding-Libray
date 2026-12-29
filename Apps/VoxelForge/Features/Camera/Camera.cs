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
            InvalidatePreview();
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
            double size = Math.Max(64.0, EffectiveRenderDistanceBlocks * 2.0);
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
            camera.Width = Math.Max(64.0, EffectiveRenderDistanceBlocks * 2.0);
            camera.NearPlaneDistance = 0.1;
            camera.FarPlaneDistance = 20000;
            if (_meshCache.Count > 0)
            {
                _chunkBuildQueueDirty = true;
                UpdateChunkVisibility();
            }
            if (refreshSelectionOverlay) RefreshSelectionOverlayAfterCameraChange();
            if (updateVisibility) UpdateChunkVisibilityForCameraMovement();
            if (invalidateViewport) RequestViewportRender();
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
            // Keep the floor horizon beyond the effective chunk render range.
            perspectiveCamera.FarPlaneDistance = Math.Max(512, EffectiveRenderDistanceBlocks * 2.5);
            if (refreshSelectionOverlay) RefreshSelectionOverlayAfterCameraChange();
            if (updateVisibility) UpdateChunkVisibilityForCameraMovement();
            if (invalidateViewport) RequestViewportRender();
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
        perspectiveCamera.FarPlaneDistance = Math.Max(512, _distance + EffectiveRenderDistanceBlocks * 2.5);
        if (refreshSelectionOverlay) RefreshSelectionOverlayAfterCameraChange();
        if (updateVisibility) UpdateChunkVisibilityForCameraMovement();
        if (invalidateViewport) RequestViewportRender();
    }

    private void UpdateChunkVisibilityForCameraMovement()
    {
        // Orbit input can arrive faster than the display refresh rate. Chunk
        // visibility is spatial, not angular: rotating within the same chunk
        // must not enqueue another dispatcher scan on every camera update.
        // Use the same stable anchor as chunk streaming. In orbit/editor mode,
        // the camera eye moves around the build while the viewed build focus stays
        // fixed; using the eye here would repeatedly trigger world scans as the
        // camera crossed chunk boundaries during an ordinary rotation.
        Point3D visibilityAnchor = GetBuildPriorityCameraPosition();
        int chunkX = (int)Math.Floor(visibilityAnchor.X / RenderChunkSize);
        int chunkY = (int)Math.Floor(visibilityAnchor.Y / RenderChunkSize);
        int chunkZ = (int)Math.Floor(visibilityAnchor.Z / RenderChunkSize);
        if (chunkX == _lastCameraVisibilityChunkX &&
            chunkY == _lastCameraVisibilityChunkY &&
            chunkZ == _lastCameraVisibilityChunkZ)
            return;

        _lastCameraVisibilityChunkX = chunkX;
        _lastCameraVisibilityChunkY = chunkY;
        _lastCameraVisibilityChunkZ = chunkZ;
        UpdateChunkVisibility();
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
        (double x, double y, double z) = CameraRules.StableUp(lookDirection.Y, _yaw);
        return new Vector3D(x, y, z);
    }

    private Point3D GetBuildFocusPoint()
    {
        if (_voxels.Count == 0 && _smallVoxels.Count == 0) return new Point3D(0, 2, 0);
        long minX = long.MaxValue, minY = long.MaxValue, minZ = long.MaxValue;
        long maxX = long.MinValue, maxY = long.MinValue, maxZ = long.MinValue;
        foreach (Cell cell in _voxels.EnumerateCells())
        {
            minX = Math.Min(minX, cell.X); maxX = Math.Max(maxX, cell.X);
            minY = Math.Min(minY, cell.Y); maxY = Math.Max(maxY, cell.Y);
            minZ = Math.Min(minZ, cell.Z); maxZ = Math.Max(maxZ, cell.Z);
        }
        foreach (Cell cell in MicroExtentCells())
        {
            minX = Math.Min(minX, cell.X); maxX = Math.Max(maxX, cell.X);
            minY = Math.Min(minY, cell.Y); maxY = Math.Max(maxY, cell.Y);
            minZ = Math.Min(minZ, cell.Z); maxZ = Math.Max(maxZ, cell.Z);
        }
        return new Point3D((minX + maxX + 1) * 0.5, Math.Clamp((minY + maxY + 1) * 0.5, 1, WorldHeight - 1), (minZ + maxZ + 1) * 0.5);
    }

    /// <summary>Blocks that span the microvoxels: single cells and compressed region corners.</summary>
    private IEnumerable<Cell> MicroExtentCells()
    {
        foreach (KeyValuePair<MicroCell, ushort> entry in _smallVoxels.EnumerateMaterializedCells())
            yield return ToBlockCell(entry.Key);
        foreach (MicroVoxelRegionDescriptor region in _smallVoxels.CaptureCompressedRegions())
        {
            yield return new Cell(region.Bounds.MinX >> 4, region.Bounds.MinY >> 4, region.Bounds.MinZ >> 4);
            yield return new Cell(region.Bounds.MaxX >> 4, region.Bounds.MaxY >> 4, region.Bounds.MaxZ >> 4);
        }
    }

    private void ResetCamera()
    {
        _focus = GetBuildFocusPoint();
        _yaw = 0.78;
        _pitch = 0.48;
        double extent = 16;
        foreach (Cell cell in _voxels.EnumerateCells())
            extent = Math.Max(extent, Math.Max(Math.Abs(cell.X - _focus.X), Math.Max(Math.Abs(cell.Y - _focus.Y), Math.Abs(cell.Z - _focus.Z))));
        foreach (Cell cell in MicroExtentCells())
        {
            double x = cell.X, y = cell.Y, z = cell.Z;
            extent = Math.Max(extent, Math.Max(Math.Abs(x - _focus.X), Math.Max(Math.Abs(y - _focus.Y), Math.Abs(z - _focus.Z))));
        }
        _distance = Math.Clamp(extent * 2.0, 25, 2048);

        // Keep the first-person spawn independent from the orbit camera. The
        // orbit camera is intentionally outside the build, but using that same
        // position for the player placed them in empty space on first entry.
        int spawnX = 0, spawnZ = 0, spawnTopY = -1;
        double nearestSpawnDistance = double.PositiveInfinity;
        var columnTops = new Dictionary<(int X, int Z), int>();
        foreach (Cell cell in _voxels.EnumerateCells())
        {
            var key = (cell.X, cell.Z);
            if (!columnTops.TryGetValue(key, out int top) || cell.Y > top)
                columnTops[key] = cell.Y;
        }
        foreach (var pair in columnTops)
        {
            double dx = pair.Key.X + 0.5 - _focus.X;
            double dz = pair.Key.Z + 0.5 - _focus.Z;
            double distance = dx * dx + dz * dz;
            if (distance < nearestSpawnDistance)
            {
                nearestSpawnDistance = distance;
                spawnX = pair.Key.X;
                spawnZ = pair.Key.Z;
                spawnTopY = pair.Value;
            }
        }
        _cameraEye = new Point3D(
            spawnX + 0.5,
            Math.Max(PlayerEyeHeight + 1.0, spawnTopY + PlayerEyeHeight + 1.05),
            spawnZ + 0.5);
        _hasInteractiveCameraPose = true;
        UpdateCamera();
    }

    private void UpdateViewportHudVisibility()
    {
        RefreshOverlays();
    }

    private void EnterInteractiveMode()
    {
        if (_twoDMode || !_editorStateInitialized) return;
        Activate();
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
        _buildViewMode = BuildViewMode.FirstPerson;
        _interactiveMenuOpen = false;
        UpdateBuildViewModeControls();
        UpdateFirstPersonInputStatusOverlay();
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        GuiPanel.Visibility = Visibility.Collapsed;
        UpdateNativeRendererBounds();
        UpdateViewportHudVisibility();
        AimCrosshair.Visibility = Visibility.Visible;
        ApplyInteractivePointerState(focusViewport: true, recenterPointer: true);
        UpdateCamera();
        _lastPreviewPoint = RendererViewportCenter;
        _lastPreviewSignature = null;
        UpdatePreview(RendererViewportCenter, minimumIntervalMilliseconds: 0);
        StartMovementFrames();
        QueueInteractivePointerRestore();
        SaveUserSettingsNow();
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
        _pointerButtonEventGate.Reset();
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
        _breakAccumulator = 0;
        _strokeUndoCaptured = false;
        _drawingAxis = null;
        _smallPlaceStrokeCells.Clear();
        _smallPlaceStrokeSet.Clear();
        ClearVoxelStrokeState(clearGeometry: true);
        _editTimer.Stop();
        ReleaseWorldPointerCapture();
    }

    private void OpenInteractiveMenu()
    {
        if (!_isInteractive || _interactiveMenuOpen) return;
        PlayUi("ui_menu_open");
        var finalMotion = StopMovementFrames(retainLatestCamera: true);
        if (finalMotion is PlayerMotionSnapshot latestMotion)
        {
            _cameraEye = latestMotion.Eye;
            _yaw = latestMotion.Yaw;
            _pitch = latestMotion.Pitch;
            UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        }
        else
        {
            CaptureCurrentInteractiveCameraPose();
        }
        CancelActiveEditStroke();
        if (_editorStateInitialized) ScheduleAutosave();
        _interactiveMenuOpen = true;
        UpdateFirstPersonInputStatusOverlay();
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        GuiPanel.Visibility = Visibility.Visible;
        UpdateBuildViewModeControls();
        UpdateNativeRendererBounds();
        UpdateViewportHudVisibility();
        AimCrosshair.Visibility = Visibility.Collapsed;
        ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
        // Deliberately do not call UpdateCamera: the first-person pose remains live
        // behind the inventory and cannot jump to the orbit camera.
        RequestViewportRender();
    }

    private void CloseInteractiveMenu()
    {
        if (!_isInteractive || !_interactiveMenuOpen) return;
        PlayUi("ui_menu_close");
        SaveUserSettingsNow();
        _interactiveMenuOpen = false;
        UpdateFirstPersonInputStatusOverlay();
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        if (Mouse.Captured is not null)
        {
            _preservePointerButtonStateOnCaptureLoss = true;
            try { Mouse.Capture(null); }
            finally { _preservePointerButtonStateOnCaptureLoss = false; }
        }
        GuiPanel.Visibility = Visibility.Collapsed;
        UpdateNativeRendererBounds();
        UpdateViewportHudVisibility();
        AimCrosshair.Visibility = Visibility.Visible;
        ApplyInteractivePointerState(focusViewport: true, recenterPointer: true);
        StartMovementFrames();
        // Camera coordinates are unchanged; this refresh only reapplies the same pose.
        UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: true);
        _lastPreviewPoint = RendererViewportCenter;
        _lastPreviewSignature = null;
        UpdatePreview(RendererViewportCenter, minimumIntervalMilliseconds: 0);
        QueueInteractivePointerRestore();
    }

    private void EngageFirstPersonAfterClick()
    {
        int attempts = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            if (!_isInteractive || _interactiveMenuOpen || Dispatcher.HasShutdownStarted)
            {
                timer.Stop();
                return;
            }

            if (!IsActive) Activate();
            UpdateNativeRendererBounds();
            ApplyInteractivePointerState(focusViewport: true, recenterPointer: true);
            bool locked = _pointerLockController.IsClipApplied;
            if (!locked && ++attempts < 10) return;
            timer.Stop();
            if (locked || _touchActive) StartMovementFrames();
            else
            {
                System.Diagnostics.Trace.WriteLine($"Mouse lock failed (active={IsActive}, view={_renderHost.IsVisibleRequested}, error={_pointerLockController.LastWin32ErrorCode})");
                ShowStatus("Mouse lock failed");
            }
        };
        timer.Start();
    }

    private void QueueInteractivePointerRestore()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished ||
                    !_isInteractive || _interactiveMenuOpen || !IsActive)
                    return;
                _pendingRawMouse.Clear();
                _rawMouseInput.ResetAbsolutePositions();
                UpdateNativeRendererBounds();
                ApplyInteractivePointerState(focusViewport: true, recenterPointer: true);
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void ExitInteractiveMode()
    {
        PlayerMotionSnapshot? finalMotion = StopMovementFrames(retainLatestCamera: true);
        if (finalMotion is PlayerMotionSnapshot latestMotion)
        {
            _cameraEye = latestMotion.Eye;
            _yaw = latestMotion.Yaw;
            _pitch = latestMotion.Pitch;
            UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
        }
        FinalizePointerInteractions();
        _buildViewMode = BuildViewMode.Spectate;
        _interactiveMenuOpen = false;
        UpdateFirstPersonInputStatusOverlay();
        _pendingRawMouse.Clear();
        _rawMouseInput.ResetAbsolutePositions();
        GuiPanel.Visibility = Visibility.Visible;
        UpdateBuildViewModeControls();
        UpdateNativeRendererBounds();
        UpdateViewportHudVisibility();
        AimCrosshair.Visibility = Visibility.Collapsed;
        ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
        UpdateCamera();
        // The pointer was held in the middle of the view; nothing is shown until it moves there.
        _previewPointerAway = true;
        InvalidatePreview();
        SaveUserSettingsNow();
        if (_editorStateInitialized) ScheduleAutosave();
    }

    private void StartMovementFrames()
    {
        if (_movementTimerRunning || !_isInteractive || _interactiveMenuOpen) return;
        _movementTimerRunning = true;

        var cts = new CancellationTokenSource();
        _playerSimulationCts = cts;
        int revision = Interlocked.Increment(ref _playerSimulationRevision);
        _playerSnapshotMailbox.SetRevision(revision, clearPending: true);
        Point3D initialEye = _cameraEye;
        double initialYaw = _yaw, initialPitch = _pitch;
        _playerSimulation.InitializePose(
            revision, initialEye, initialYaw, initialPitch,
            _lastAppliedCameraPoseSequence, _lastAppliedInputSequence);
        _playerSimulationTask = Task.Run(() => _playerSimulation.RunAsync(revision, cts.Token));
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
        PlayerMotionSnapshot? canonicalSnapshot = _playerSimulation.GetLatestPose(stoppedRevision);
        PlayerMotionSnapshot? pendingSnapshot = canonicalSnapshot is null
            ? _playerSnapshotMailbox.TakeLatest()
            : null;
        PlayerMovementPoseSnapshot? latestPose = PlayerMovementPoseSelector.SelectForRestart(
            stoppedRevision,
            ToMovementPose(canonicalSnapshot),
            ToMovementPose(pendingSnapshot));
        if (latestPose is not PlayerMovementPoseSnapshot latest || !retainLatestCamera)
            return null;

        _lastAppliedCameraPoseSequence = latest.PoseSequence;
        _lastAppliedInputSequence = latest.InputSequence;
        return new PlayerMotionSnapshot(
            latest.Revision,
            new Point3D(latest.Eye.X, latest.Eye.Y, latest.Eye.Z),
            latest.Yaw,
            latest.Pitch,
            latest.PoseSequence,
            latest.InputSequence);
    }

    private static PlayerMovementPoseSnapshot? ToMovementPose(PlayerMotionSnapshot? snapshot) =>
        snapshot is PlayerMotionSnapshot value
            ? new PlayerMovementPoseSnapshot(
                value.Revision,
                new PlayerPosition(value.Eye.X, value.Eye.Y, value.Eye.Z),
                value.Yaw, value.Pitch, value.PoseSequence, value.InputSequence)
            : null;

    private void ApplyLatestPlayerMotionSnapshot()
    {
        if (!_movementTimerRunning) return;
        PlayerMotionSnapshot? snapshot = _playerSnapshotMailbox.TakeLatest();
        if (snapshot is not PlayerMotionSnapshot latest ||
            latest.Revision != Volatile.Read(ref _playerSimulationRevision)) return;

        _cameraEye = latest.Eye;
        _yaw = latest.Yaw;
        _pitch = latest.Pitch;
        _lastAppliedCameraPoseSequence = latest.PoseSequence;
        _lastAppliedInputSequence = latest.InputSequence;
        // The selection overlay refresh keeps drag grips where hit testing expects them.
        UpdateCamera(updateVisibility: false, invalidateViewport: false);
        int streamChunkX = (int)Math.Floor(_cameraEye.X / RenderChunkSize);
        int streamChunkY = (int)Math.Floor(_cameraEye.Y / RenderChunkSize);
        int streamChunkZ = (int)Math.Floor(_cameraEye.Z / RenderChunkSize);
        if (NoteStreamingMotion() || // turned, or the path ahead moved on
            streamChunkX != _lastStreamCameraChunkX || streamChunkY != _lastStreamCameraChunkY || streamChunkZ != _lastStreamCameraChunkZ)
        {
            _chunkBuildQueueDirty = true;
            UpdateChunkVisibility();
        }

        // Pointer movement is handled by WorldView_MouseMove. Only re-test the
        // center ray when the camera actually moved while a stroke is held.
        Point aim = RendererViewportCenter;
        _lastPreviewPoint = aim;
        if (_leftDragging) HandleBreakMovement(aim);
        else if (_rightDragging) HandlePlaceMovement(aim);
        else UpdatePreview(aim, minimumIntervalMilliseconds: 0);
    }

    private Point3D MoveCameraForSimulation(Point3D eye, Vector3D delta)
    {
        MoveCameraWithCollisionSimulation(ref eye, delta);
        return eye;
    }

    private void ApplyInteractivePointerState(
        bool focusViewport, bool recenterPointer, bool forceUnlocked = false)
    {
        bool viewportAvailable = OpenGlViewport.IsVisible && IsVisible &&
            WindowState != System.Windows.WindowState.Minimized && _renderHost.IsVisibleRequested;
        bool locked = !forceUnlocked && !_touchActive && PointerLockRules.ShouldKeepPointerClipped(
            _isInteractive, _interactiveMenuOpen, IsActive, viewportAvailable,
            RendererViewportWidthDip, RendererViewportHeightDip);

        if (!locked)
        {
            _pointerButtonEventGate.Reset();
            _pointerButtonRecoveryTimer.Stop();
            _pointerLockController.SetLocked(false);
            ReleaseWorldPointerCapture();
            return;
        }

        if (focusViewport)
            FocusViewportForPointerInput(restoreGameplayFocus: _isInteractive && !_interactiveMenuOpen);
        _pointerLockController.SetLocked(true);
        if (!_pointerButtonRecoveryTimer.IsEnabled)
            _pointerButtonRecoveryTimer.Start();
        if (recenterPointer)
        {
            _renderHost.CenterCursorInClientArea();
            _lastMouse = GetCurrentRendererPointerPosition();
            _pointerLockController.RefreshClip();
        }
    }

    private void InitializeRawMouseInput()
    {
        if (!_rawMouseInput.Initialize())
            ShowStatus("Raw mouse off");
    }

    private bool ConsumePendingRawLook()
    {
        OrderedMouseDeltaSnapshot input = _pendingRawMouse.ConsumeOrdered();
        _lastAppliedInputSequence = input.Sequence;
        double rawDx = input.X, rawDy = input.Y;
        if (Math.Abs(rawDx) + Math.Abs(rawDy) <= 0.001) return false;

        // Match the original reference pointer-lock feel: 100% sensitivity is 0.15 degrees
        // per unadjusted relative mouse count. Raw Input counts are device-relative,
        // so no WPF-DIP or display-DPI conversion is applied.
        // Match Minecraft Java's sensitivity curve: f=(s*0.6)+0.2; gain=f^3*8.
        // Minecraft's displayed percentage is normalized setting × 200; 100% is s=0.5.
        double curve = _mouseSensitivity * 0.6 + 0.2;
        double minecraftGain = curve * curve * curve * 8.0;
        const double radiansPerCount = ReferenceMouseDegreesPerRawCount * Math.PI / 180.0;
        double lookGain = radiansPerCount * minecraftGain;
        _yaw -= rawDx * lookGain;
        _pitch = Math.Clamp(_pitch - rawDy * lookGain,
            -Math.PI / 2 + 0.01, Math.PI / 2 - 0.01);
        _lastAppliedCameraPoseSequence++;
        return true;
    }

    private void ApplyPendingLookBeforePointerAction()
    {
        if (!_isInteractive || _interactiveMenuOpen) return;

        if (_movementTimerRunning)
        {
            PlayerMotionSnapshot? latest = _playerSimulation.ApplyPendingLookBeforeAction(
                Volatile.Read(ref _playerSimulationRevision));
            if (latest is not PlayerMotionSnapshot pose) return;

            bool poseChanged = _cameraEye != pose.Eye ||
                Math.Abs(_yaw - pose.Yaw) > 1e-12 ||
                Math.Abs(_pitch - pose.Pitch) > 1e-12 ||
                _lastAppliedCameraPoseSequence != pose.PoseSequence;
            _cameraEye = pose.Eye;
            _yaw = pose.Yaw;
            _pitch = pose.Pitch;
            _lastAppliedCameraPoseSequence = pose.PoseSequence;
            _lastAppliedInputSequence = pose.InputSequence;
            if (poseChanged)
                UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: true);
            return;
        }

        if (!ConsumePendingRawLook()) return;
        UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: true);
    }

}
