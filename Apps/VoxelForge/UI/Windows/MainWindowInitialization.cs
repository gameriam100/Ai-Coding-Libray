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

public partial class MainWindow : Window
{
    public MainWindow()
    {
        _materials = new(_blocks);
        _voxels = new(_materials);
        _hierarchicalVoxelWorld = new(PopulateHierarchicalVoxelChunk);
        _voxels.DataReplaced += () => _hierarchicalVoxelWorld.Invalidate(VoxelResolution.WholeBlock);
        _smallVoxels.DataReplaced += () => _hierarchicalVoxelWorld.Invalidate(VoxelResolution.MicroVoxel);
        _smallVoxels.CompressedRegionAdded += OnCompressedMicroVoxelRegionAdded;
        _dispatcherLatencyProbe = new System.Threading.Timer(DispatcherLatencyProbe_TimerTick, null, Timeout.Infinite, Timeout.Infinite);
        // Give event handlers a valid selection before XAML initialization fires control events.
        SelectedBlock = _blocks.FirstOrDefault(b => b.Id == "grass_block")
            ?? _blocks.FirstOrDefault()
            ?? throw new InvalidOperationException("VoxelForge has no registered blocks.");
        _suppressUiEvents = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _suppressUiEvents = false;
        }
        _diagnosticsHudOverlay = new DiagnosticsHudOverlayHost(
            RunBenchmark_Click, StopBenchmark_Click, CopyDiagnostics_Click);
        InitializeBenchmarkSuite();
        _performanceDiagnostics = new PerformanceDiagnosticsTracker(_performancePhases);
        _performanceDiagnostics.PhaseWindowCompleted += OnPerformancePhaseWindowCompleted;
        _renderBackend = new VoxelOpenGlRenderer(_performancePhases);
        _renderCoordinator = new RenderBackendCoordinator(_renderBackend);
        _renderHost = new OpenTkRenderHost(_renderCoordinator);
        _pointerLockController = new FirstPersonPointerLockController(
            TryGetFirstPersonPointerClipBounds,
            new Win32PointerClipApi(),
            SetFirstPersonCursorHidden);
        _pointerLockController.FailureRecorded += PointerLockController_FailureRecorded;
        _renderHost.ContextReady += RenderHost_ContextReady;
        _renderHost.FramebufferResized += RenderHost_FramebufferResized;
        _renderHost.PointerButtonChanged += RenderHost_PointerButtonChanged;
        _renderHost.PointerMoved += RenderHost_PointerMoved;
        _renderHost.PointerWheel += RenderHost_PointerWheel;
        _renderHost.MenuToggleRequested += RenderHost_MenuToggleRequested;
        _renderHost.KeyPressed += RenderHost_KeyPressed;
        _renderHost.TouchPointer += RenderHost_Touch;
        PreviewTouchDown += (_, _) => NoteTouch();
        _renderHost.FrameRendered += RenderHost_FrameRendered;
        GuiPanel.IsVisibleChanged += (_, _) => ApplyShell();
        SidePanel.SizeChanged += (_, _) => UpdateNativeRendererBounds();
        OpenGlViewport.IsVisibleChanged += (_, _) =>
        {
            UpdateNativeRendererBounds();
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
        };
        _renderHost.Failed += RenderHost_Failed;
        _renderHost.Closed += RenderHost_Closed;
        LayoutUpdated += (_, _) =>
        {
            if (_benchmarkRunning)
                _performancePhases.RecordLayoutUpdated();
        };
        _workerSchedulerWindowTimer.Tick += WorkerSchedulerWindowTimer_Tick;
        _framePacingRetryTimer.Tick += FramePacingRetryTimer_Tick;
        _resourceMetricsTimer.Tick += ResourceMetricsTimer_Tick;
        _settingsSaveTimer.Tick += (_, _) => SaveUserSettingsNow();
        _statusToastTimer.Tick += (_, _) =>
        {
            _statusToastTimer.Stop();
            StatusToast.Visibility = Visibility.Collapsed;
            if (_statusPopup is not null) _statusPopup.IsOpen = false;
        };
        _skyTimeUiTimer.Tick += SkyTimeUiTimer_Tick;
        _skyTimeUiTimer.Start();
        Deactivated += (_, _) => RefreshOverlays();
        Activated += (_, _) => RefreshOverlays();
        OpenGlViewport.SizeChanged += (_, _) => RefreshOverlays();
        LocationChanged += (_, _) => RefreshOverlays();
        Closed += (_, _) =>
        {
            _settingsSaveTimer.Stop(); _skyTimeUiTimer.Stop();
            _pointerButtonRecoveryTimer.Stop();
            DetachWindowMessageHook();
            _pointerLockController.Dispose();
        };
        _performancePhases.SetEnabled(false);
        _playerSimulation = new PlayerSimulationService(
            _pendingRawMouse,
            _playerSnapshotMailbox,
            () => _mouseSensitivity,
            () => _moveSpeed,
            () => Volatile.Read(ref _playerSimulationRevision),
            timestamp => Interlocked.Exchange(ref _lastInteractiveInputTimestamp, timestamp),
            RequestViewportRender,
            MoveCameraForSimulation,
            _performancePhases,
            speed => _positionalAudio?.SetMovementSpeed(speed));
        _rawMouseInput = new RawMouseInputService(
            this,
            () => _isInteractive && !_interactiveMenuOpen && IsActive,
            () => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                UpdateNativeRendererBounds();
                ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
            })),
            () => Interlocked.Exchange(ref _lastInteractiveInputTimestamp, System.Diagnostics.Stopwatch.GetTimestamp()),
            _renderHost.CenterCursorInClientArea,
            _pendingRawMouse,
            () => _isInteractive && !_interactiveMenuOpen && IsActive &&
                IsFirstPersonPointerSourceActive(PointerButtonInputSource.RawInput),
            RawMouseButtonChanged,
            () => _isInteractive && !_interactiveMenuOpen && _selectionDrag is not null,
            RawSelectionDragDelta);
        // Load saved rendering preferences before creating the fixed OpenGL context.
        LoadUserSettings();
        MemoryBudget.ConfigureMemoryLimit(_memoryBudgetGb);
        // The GPU is unknown until the context exists; start from CPU and RAM.
        ApplyHardwareTuning("", 0, softwareRenderer: false);
        if (!_graphicsPresetInitialized || _graphicsPreset == "Auto")
            ApplyGraphicsPreset(saveSettings: _presetMigrated);

        _renderBackend.RenderWorkReady += RenderBackend_RenderWorkReady;
        _renderBackend.ViewDistanceLowered += RenderBackend_ViewDistanceLowered;
        RayFallback.Requested = RayFallback_Requested;
        SourceInitialized += Window_SourceInitialized;
        ShowSideTab(tools: false);
        BuildColorSwatches();
        BuildCredits();
        StructuresListBox.ItemsSource = _structures;
        MoveSpeedSlider.AddHandler(
            UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(MoveSpeedSlider_PreviewMouseWheel),
            handledEventsToo: true);
        WaypointsListBox.ItemsSource = _waypoints;
        OpenGlViewport.SizeChanged += (_, _) =>
        {
            _renderBackend.NotifyViewportResized();
            UpdateNativeRendererBounds();
            UpdateCamera();
            if (_editorStateInitialized) UpdateChunkVisibility(true);
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
        };
        OpenGlViewport.LostMouseCapture += WorldView_LostMouseCapture;
        LocationChanged += (_, _) =>
        {
            UpdateNativeRendererBounds();
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
            UpdateFramePacingSettings();
        };
        SizeChanged += (_, _) =>
        {
            UpdateShellForSize();
            UpdateNativeRendererBounds();
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
        };
        StateChanged += Window_StateChanged;
        IsVisibleChanged += Window_IsVisibleChanged;
        ContentRendered += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(InitializeEditorAfterFirstPaint));
        _editTimer.Tick += EditTimer_Tick;
        _orbitCameraUpdateTimer.Tick += (_, _) =>
        {
            _orbitCameraUpdateTimer.Stop();
            if (!_orbitCameraUpdatePending) return;
            _orbitCameraUpdatePending = false;
            UpdateCamera();
        };
        _pointerButtonRecoveryTimer.Tick += (_, _) =>
        {
            if (_pointerLockController.IsLocked)
                RecoverMissedFirstPersonPointerReleases();
            else
                _pointerButtonRecoveryTimer.Stop();
        };
        _autosaveTimer.Tick += AutosaveTimer_Tick;
        _particleTimer.Tick += ParticleTimer_Tick;
        Deactivated += (_, _) =>
        {
            PlayerMotionSnapshot? finalMotion = StopMovementFrames(retainLatestCamera: true);
            if (finalMotion is PlayerMotionSnapshot latestMotion)
            {
                _cameraEye = latestMotion.Eye;
                _yaw = latestMotion.Yaw;
                _pitch = latestMotion.Pitch;
                UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
            }
            // Player movement changes the camera pose without editing blocks. Persist
            // that pose on focus loss so the next join does not restore an older spawn.
            if (_editorStateInitialized && _isInteractive)
                ScheduleAutosave();
            ResetTouch();
            FinalizePointerInteractions();
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false, forceUnlocked: true);
        };
        Activated += (_, _) =>
        {
            RequestViewportRender();
            if (_isInteractive && !_interactiveMenuOpen)
            {
                _pendingRawMouse.Clear();
                _rawMouseInput.ResetAbsolutePositions();
                UpdateNativeRendererBounds();
                ApplyInteractivePointerState(focusViewport: true, recenterPointer: true);
                StartMovementFrames();
            }
        };
        _chunkBuildDebounceTimer.Tick += (_, _) =>
        {
            _chunkBuildDebounceTimer.Stop();
            UpdateChunkVisibility(true);
        };
        _chunkStreamingTimer.Tick += (_, _) =>
        {
            _chunkStreamingTimer.Stop();
            UpdateChunkVisibility();
        };
        // Movement, edit-queue and particle timers are started only while active.
        Loaded += (_, _) =>
        {
            InitializePositionalAudio();
            UpdateCamera();
            UpdateSelectionActionDescription();
            if (_editorStateInitialized) UpdateChunkVisibility(true);
            _renderHost.Start(new WindowInteropHelper(this).Handle);
            UpdateNativeRendererBounds();
            RequestViewportRender();
            OpenGlViewport.Focus();
            UpdateFramePacingSettings();
        };
    }

}
