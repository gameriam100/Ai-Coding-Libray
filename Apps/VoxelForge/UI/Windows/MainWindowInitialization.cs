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
        for (int i = 0; i < _blocks.Count; i++) _blockLayerBases[_blocks[i].Id] = i * 3;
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
        _renderBackend = new VoxelOpenGlRenderer(_performancePhases, _demo7World);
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
        _renderHost.FrameRendered += RenderHost_FrameRendered;
        GuiPanel.IsVisibleChanged += (_, _) => UpdateNativeRendererBounds();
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
        };
        _skyTimeUiTimer.Tick += SkyTimeUiTimer_Tick;
        _skyTimeUiTimer.Start();
        _skyAnimationTimer.Tick += (_, _) => RequestViewportRender();
        Deactivated += (_, _) => RefreshHotbar();
        Activated += (_, _) => RefreshHotbar();
        OpenGlViewport.SizeChanged += (_, _) => RefreshHotbar();
        Closed += (_, _) =>
        {
            _settingsSaveTimer.Stop(); _skyTimeUiTimer.Stop(); _skyAnimationTimer.Stop();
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
            _performancePhases);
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
        if (!_graphicsPresetInitialized)
            ApplyGraphicsPreset(saveSettings: false);

        _activeAntiAliasingSamples = 0;
        _renderBackend.RenderWorkReady += RenderBackend_RenderWorkReady;
        SourceInitialized += Window_SourceInitialized;
        StructuresListBox.ItemsSource = _structures;
        BlockPaletteGrid.PreviewMouseWheel += BlockPalette_PreviewMouseWheel;
        MoveSpeedSlider.AddHandler(
            UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(MoveSpeedSlider_PreviewMouseWheel),
            handledEventsToo: true);
        WaypointsListBox.ItemsSource = _waypoints;
        OpenGlViewport.SizeChanged += (_, _) =>
        {
            if (GuiPanel is not null)
            {
                GuiPanel.Width = ActualWidth <= 950 ? 290 : 380;
                SidePanel.Width = Math.Clamp(ActualWidth * 0.2875, 288, 359);
            }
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
        _cameraQualityRestoreTimer.Tick += (_, _) =>
        {
            _cameraQualityRestoreTimer.Stop();
            RequestViewportRender();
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
            _skyAnimationTimer.Stop();
            PlayerMotionSnapshot? finalMotion = StopMovementFrames(retainLatestCamera: true);
            if (finalMotion is PlayerMotionSnapshot latestMotion)
            {
                _cameraEye = latestMotion.Eye;
                _yaw = latestMotion.Yaw;
                _pitch = latestMotion.Pitch;
                UpdateCamera(updateVisibility: false, refreshSelectionOverlay: false, invalidateViewport: false);
            }
            FinalizePointerInteractions();
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false, forceUnlocked: true);
        };
        Activated += (_, _) =>
        {
            UpdateSkyAnimationTimer();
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
            UpdateCamera();
            UpdateSelectionActionDescription();
            UpdateSelectionPickBanner();
            if (_editorStateInitialized) UpdateChunkVisibility(true);
            _renderHost.Start(new WindowInteropHelper(this).Handle);
            UpdateNativeRendererBounds();
            RequestViewportRender();
            OpenGlViewport.Focus();
            UpdateFramePacingSettings();
        };
    }

}
