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
    private static readonly string[] ResourceByteUnits = ["B", "KB", "MB", "GB", "TB"];
    private const int WorldHeight = 300;
    private const int RenderChunkSize = 16;
    private static readonly CpuHardwareProfile CpuHardware = CpuHardwareProfile.Detect();
    private static readonly int MaximumConcurrentChunkBuildJobs = CpuHardware.MaximumSafeMeshWorkers;
    private const int MinRenderDistanceChunks = 2;
    private const int MaxRenderDistanceChunks = 31;
    private const int DefaultRenderDistanceChunks = 12;
    private const int DefaultVerticalRenderDistanceChunks = 8;
    // Dispatch chunk builds at frame cadence. The former 120 ms throttle
    // exposed the world as a slow trickle of individual chunks even when worker
    // and memory budgets had capacity for a complete nearby chunk ring.
    private const int ChunkStreamDelayMilliseconds = 16;
    private const double DefaultRenderDistance = DefaultRenderDistanceChunks * RenderChunkSize;
    private const double PlayerWidth = 0.6;
    private const double PlayerHeight = 1.8;
    private const double PlayerEyeHeight = 1.62;
    // Native first-person control values tuned against the original HTML reference.
    private const double ReferenceMouseDegreesPerRawCount = 0.15;
    private const double CameraBoundaryPadding = 10.0;
    private const double CameraBoundaryInset = 0.35;
    private static readonly (int X, int Y, int Z)[] ParticleFaceNormals =
    [
        (1, 0, 0), (-1, 0, 0),
        (0, 1, 0), (0, -1, 0),
        (0, 0, 1), (0, 0, -1)
    ];
    private static readonly Color PreviewValidColor = Color.FromRgb(0, 0, 0);
    private static readonly Color PreviewWarningColor = Color.FromRgb(0, 0, 0);
    private static readonly Color PreviewInvalidColor = Color.FromRgb(0, 0, 0);
    private static readonly Color PreviewBreakTargetColor = Color.FromRgb(0, 0, 0);
    private static readonly SolidColorBrush PlacementHintValidBackground = CreateFrozenBrush(Color.FromArgb(232, 240, 253, 244));
    private static readonly SolidColorBrush PlacementHintWarningBackground = CreateFrozenBrush(Color.FromArgb(238, 255, 251, 235));
    private static readonly SolidColorBrush PlacementHintBlockedBackground = CreateFrozenBrush(Color.FromArgb(238, 254, 242, 242));
    private static readonly SolidColorBrush PlacementHintValidBorder = CreateFrozenBrush(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush PlacementHintWarningBorder = CreateFrozenBrush(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush PlacementHintBlockedBorder = CreateFrozenBrush(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush PlacementHintValidText = CreateFrozenBrush(Color.FromRgb(22, 101, 52));
    private static readonly SolidColorBrush PlacementHintWarningText = CreateFrozenBrush(Color.FromRgb(146, 64, 14));
    private static readonly SolidColorBrush PlacementHintBlockedText = CreateFrozenBrush(Color.FromRgb(153, 27, 27));


    private ImageBrush PixelPreviewBrush(BitmapSource bitmap)
    {
        if (_pixelPreviewBrushCache.TryGetValue(bitmap, out ImageBrush? cached)) return cached;
        var brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
        _pixelPreviewBrushCache[bitmap] = brush;
        return brush;
    }

    private readonly List<BlockDefinition> _blocks = CreateBlockRegistry();
    private readonly VoxelMaterialRegistry _materials;
    private readonly RleVoxelWorld _voxels;
    private readonly CollisionOccupancyMap _collisionOccupancy = new();
    private readonly CollisionOccupancyMap _microCollisionOccupancy = new();
    private readonly CustomShapeCollisionMap _customShapeCollision = new();
    // Microvoxels use integer coordinates at 1/16 of a normal block per axis.
    // Saved structures currently include full blocks; microvoxels remain a separate layer.
    // Tiny voxels store compact shared material IDs, never per-cell BlockDefinition references.
    private readonly MicroVoxelStorage _smallVoxels = new();
    private readonly Dictionary<Cell, BlockAttributeState> _blockAttributes = new();
    private readonly HashSet<Cell> _attributeSelectedBlocks = new();
    private readonly HashSet<Cell> _lightSourceCellsPendingRefresh = new();
    private bool _attributePickMode;
    private readonly Dictionary<string, int> _blockLayerBases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<UIElement>> _paletteElementCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<BlockDefinition>> _paletteBlocksCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<BitmapSource, ImageBrush> _pixelPreviewBrushCache = new();
    private readonly Dictionary<RenderChunkKey, List<RleVoxelSpan>> _cellsByChunk = new();
    private readonly Dictionary<RenderChunkKey, HashSet<MicroCell>> _smallCellsByChunk = new();
    private readonly ChunkBuildVersionTracker<RenderChunkKey> _chunkBuildVersions = new();
    private readonly Dictionary<RenderChunkKey, CancellationTokenSource> _chunkBuildCancellations = new();
    private readonly Dictionary<RenderChunkKey, DateTime> _chunkDirtySince = new();
    private readonly HashSet<RenderChunkKey> _chunkMeshesKnown = new();
    private readonly HashSet<RenderChunkKey> _urgentChunkBuilds = new();
    // Reused by chunk visibility updates to avoid per-boundary ToArray allocations.
    private readonly List<RenderChunkKey> _chunkMeshRemovalBuffer = new();
    private readonly List<RenderChunkKey> _urgentChunkRemovalBuffer = new();
    private readonly HashSet<Cell> _pendingRenderCells = new();
    private readonly CpuWorkerScheduler _cpuWorkerScheduler = new(CpuHardware);
    private readonly SemaphoreSlim _meshBuildGate = new(MaximumConcurrentChunkBuildJobs, MaximumConcurrentChunkBuildJobs);
    private readonly CancellationTokenSource _renderShutdown = new();
    private long _voxelRevision;
    private long _chunkManifestRevision;
    private long _publishedChunkManifestRevision = -1;
    private RenderChunkKey[] _cachedRenderChunkKeys = Array.Empty<RenderChunkKey>();
    private int _lastChunkPrioritySortX = int.MinValue;
    private int _lastChunkPrioritySortY = int.MinValue;
    private int _lastChunkPrioritySortZ = int.MinValue;
    private bool _chunkPrioritySortRefreshPending;
    private bool _chunkBuildQueueDirty = true;
    private int _chunkPrioritySortRevision;
    private bool _chunkPrioritySortPending;
    private int _chunkVisibilityUpdatePending;
    private int _chunkVisibilityForcePending;
    private bool _editorInitializationStarted;
    private bool _editorStateInitialized;
    private int _activeChunkBuildJobs;
    private string? _lastPreviewSignature;
    private bool _previewGeometryActive;
    private float[] _lastPreviewGeometryVertices = Array.Empty<float>();
    private DateTime _lastPreviewBuild = DateTime.MinValue;
    private DateTime _lastEditTick = DateTime.UtcNow;
    private readonly ObservableCollection<StructureRecord> _structures = new();
    private readonly ObservableCollection<WaypointRecord> _waypoints = new();
    private readonly HashSet<string> _favoriteIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _recentIds = new();
    private readonly Stack<RleVoxelWorld.Snapshot> _undo = new();
    private readonly Stack<RleVoxelWorld.Snapshot> _redo = new();
    private readonly Queue<Cell> _placeQueue = new();
    private readonly HashSet<Cell> _placeQueueSet = new();
    private readonly Queue<Cell> _breakQueue = new();
    private readonly HashSet<Cell> _breakQueueSet = new();
    private readonly List<ParticleState> _particles = new();
    private readonly Stack<ParticleState> _particlePool = new();
    private readonly ParticleInstance[] _particleUploadBuffer = new ParticleInstance[1024];

    private SelectionDragState? _selectionDrag;
    private Vector _selectionDragTotal;

    private BlockDefinition? _selectedBlockValue;
    private BlockDefinition SelectedBlock
    {
        get => _selectedBlockValue ??= _blocks.FirstOrDefault(block => block.Id == "grass_block")
            ?? _blocks.FirstOrDefault()
            ?? throw new InvalidOperationException("The block registry is empty.");
        set => _selectedBlockValue = value ?? throw new ArgumentNullException(nameof(value));
    }
    private string _activeTab = "menu";
    private string _activeSettingsPage = "menu";
    private string _activeCategory = "terrain";
    private string _editorMode = "Vanilla";
    private bool _selectionModeEnabled;
    private string _brushMode = "Vanilla";
    private string _drawingPlane = "Floor";
    private string _brushShape = "Cube";
    private string _buildSpeed = "normal";
    private string _placeSpeed = "normal";
    private bool _strokeActive;
    private bool _strokeIsPlacement;
    private bool _strokeFaceLockActive;
    private bool _strokePreviewTruncated;
    private Cell? _strokeStartCell;
    private Cell? _strokeLastCenter;
    private Vector3D _strokeFaceNormal = new(0, 1, 0);
    private int _strokeFaceAxis = 1;
    private int _strokeFaceSign = 1;
    private double _strokeFacePlane;
    private int _strokePlacementAxisCell;
    private int _strokeBreakAxisCell;
    private int? _strokeLineAxis;
    private bool _strokeShiftLockActive;
    private bool _axisLockEnabled;
    private Cell? _strokeLineAnchorCell;
    private readonly List<Cell> _strokeCenterCells = new();
    private readonly HashSet<Cell> _strokeCenterSet = new();
    private readonly HashSet<Cell> _strokePreviewCells = new();
    private const int MaximumStrokePreviewCells = 8192;
    private SmartPlacementResolver.Result? _lastPlacementResolution;
    private int _brushSize = 1;
    private bool _mirrorX;
    private bool _mirrorY;
    private bool _connectedBlocks;
    private bool _selectionVisible = true;
    private bool _isPinned;
    private bool _isInteractive;
    private bool _interactiveMenuOpen;
    private bool _movementTimerRunning;
    private CancellationTokenSource? _playerSimulationCts;
    private Task? _playerSimulationTask;
    private int _playerSimulationRevision;
    private bool _hasInteractiveCameraPose;
    private bool _isOrbiting;
    private bool _leftDragging;
    private bool _rightDragging;
    private bool _strokeUndoCaptured;
    private bool _infiniteRange;
    private bool _noClip;
    private bool _twoDMode;
    private bool _smallBlocksMode = false;
    private MicroCell? _lastSmallBreakCell;
    private MicroCell? _lastSmallPlaceCell;
    private readonly Stack<Dictionary<MicroCell, string>> _smallUndo = new();
    private readonly Stack<Dictionary<MicroCell, string>> _smallRedo = new();
    private bool _placeSounds = true;
    private bool _breakSounds = true;
    private bool _particlesEnabled = true;
    private bool _suppressUiEvents;
    private bool _loadingProject;
    private int _selectionPickMode;
    private int _activePaletteIndex;
    private PositionalAudioEngine? _positionalAudio;
    private const double MaximumSoundDistance = 80.0;
    private Cell? _selectionA;
    private Cell? _selectionB;
    private string? _drawingAxis;
    private double _drawingPlaneCoordinate;
    private double _placeAccumulator;
    private double _breakAccumulator;
    private double _effectsVolume = 0.6;
    private double _mouseSensitivity = 0.5;
    private double _moveSpeed = 1.0;
    private double _blockRange = 6;
    private double _fieldOfView = 70;
    private double _yaw = 0.78;
    private double _pitch = 0.48;
    private double _distance = 25;
    private Point3D _focus = new(8, 2, 8);
    private Point3D _cameraEye = new(8, 5, 28);
    private PerspectiveCamera? _perspectiveCamera;
    private OrthographicCamera? _orthographicCamera;
    private Camera? CurrentCamera => _twoDMode && !_isInteractive ? _orthographicCamera : _perspectiveCamera;
    private DateTime _lastParticleTick = DateTime.UtcNow;
    private readonly Dictionary<BitmapSource, Color[]> _particleTextureColorCache = new(ReferenceEqualityComparer.Instance);
    private Point _lastMouse;
    private Point _lastPreviewPoint;
    private double _lastPointerDeltaX;
    private double _lastPointerDeltaY;
    private long _lastPointerMotionTimestamp;
    private readonly AtomicMouseDeltaBuffer _pendingRawMouse = new();
    private readonly PlayerMotionMailbox _playerSnapshotMailbox = new();
    private readonly PerformancePhaseCollector _performancePhases = new();
    private readonly PerformanceDiagnosticsTracker _performanceDiagnostics;
    private readonly System.Threading.Timer _dispatcherLatencyProbe;
    private int _dispatcherLatencyProbeRunning;
    private readonly DispatcherTimer _workerSchedulerWindowTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _resourceMetricsTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _settingsSaveTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _statusToastTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _skyTimeUiTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _skyAnimationTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
    private readonly DispatcherTimer _framePacingRetryTimer = new(DispatcherPriority.Render);
    private bool _updatingSkyTimeUi;
    private double? _savedSkyTime;
    private double _savedSkyTimeSpeed = 1.0;
    private SystemResourceMonitor? _systemResourceMonitor;
    private PerformancePhaseSnapshot _lastPerformancePhaseWindow;
    private DateTime _lastPerformancePhaseWindowUtc;
    private readonly DispatcherTimer _orbitCameraUpdateTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
    // Restore full render resolution shortly after orbit input stops; the low-resolution
    // motion pass reduces fragment work on integrated GPUs without permanently changing quality.
    private readonly DispatcherTimer _cameraQualityRestoreTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
    private long _lastOrbitCameraInputTimestamp;
    private bool _orbitCameraUpdatePending;
    private int _lastCameraVisibilityChunkX = int.MinValue;
    private int _lastCameraVisibilityChunkY = int.MinValue;
    private int _lastCameraVisibilityChunkZ = int.MinValue;
    private int _viewportInvalidationPending;
    private long _lastFramePacingTimestamp;
    private long _framePacingElapsedTicks;
    private RawMouseInputService _rawMouseInput = null!;
    private PlayerSimulationService _playerSimulation = null!;
    private bool _cursorClipped;
    private long _lastInteractiveInputTimestamp;
    private int _maxFrameRate = 60;
    private int _antiAliasingSamples;
    private int _activeAntiAliasingSamples;
    private bool _softwareGpuWarningShown;
    private double _renderDistanceBlocks = DefaultRenderDistance;
    private int _verticalRenderDistanceChunks = DefaultVerticalRenderDistanceChunks;
    private int RenderDistanceChunks => MemoryBudget.ClampRadius(Math.Clamp(
        (int)Math.Round(_renderDistanceBlocks / RenderChunkSize),
        MinRenderDistanceChunks, MaxRenderDistanceChunks), MinRenderDistanceChunks);
    private int HorizontalRenderDistanceChunks => RenderDistanceChunks;
    private int VerticalRenderDistanceChunks => Math.Clamp(
        _verticalRenderDistanceChunks, MinRenderDistanceChunks, MaxRenderDistanceChunks);
    private double EffectiveRenderDistanceBlocks => RenderDistanceChunks * (double)RenderChunkSize;
    private double _renderResolutionScale = 1.0;
    private bool _showEditorGrid = true;
    private int _gridDetail = 2;
    private long _lastRenderTimestamp;
    private long _lastUploadGpuTimingSampleTimestamp;
    private long _fpsWindowStartTimestamp;
    private long _lastSuccessfulRenderTimestamp;
    private long _lastDiagnosticsHudUpdateTimestamp;
    private int _fpsFrameCount;
    private DateTime _lastChangeTime = DateTime.UtcNow;
    private bool _autosaveDirty;
    private bool _autosaveInProgress;
    private int _autosaveRevision;
    private Dictionary<string, string>? _autosaveChunkFiles;
    private string? _currentProjectPath;
    private ProjectDto? _worldBeforeBlockMaker;
    private bool _isBuildingCustomBlock;
    private Point3D _strokeLastCameraEye;
    private double _strokeVerticalMotionRemainder;
    private bool _strokeHasVerticalPlayerMotion;

    private readonly DispatcherTimer _editTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    // Autosave runs at background dispatcher priority and only after the user is idle.
    private readonly DispatcherTimer _autosaveTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _particleTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly DispatcherTimer _chunkBuildDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(135) };
    private readonly DispatcherTimer _chunkStreamingTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(ChunkStreamDelayMilliseconds)
    };
    private int _lastStreamCameraChunkX = int.MinValue;
    private int _lastStreamCameraChunkY = int.MinValue;
    private int _lastStreamCameraChunkZ = int.MinValue;
    private int _lastStreamRenderRadius = -1;
    private int _lastStreamVerticalRenderRadius = -1;
    private long _nextChunkStreamDispatchTimestamp;
    private readonly IVoxelRenderBackend _renderBackend;
    private readonly RenderBackendCoordinator _renderCoordinator;
    private readonly OpenTkRenderHost _renderHost;
    private readonly DiagnosticsHudOverlayHost _diagnosticsHudOverlay;
    private Border DiagnosticsHudBorder => _diagnosticsHudOverlay.Border;
    private TextBlock DiagnosticsHudText => _diagnosticsHudOverlay.DiagnosticsText;
    private Button RunBenchmarkButton => _diagnosticsHudOverlay.RunButton;
    private Button StopBenchmarkButton => _diagnosticsHudOverlay.StopButton;
    private TextBlock BenchmarkStatusText => _diagnosticsHudOverlay.StatusText;
    private TextBlock BenchmarkResultsText => _diagnosticsHudOverlay.ResultsText;
    private int _rendererPixelWidth = 1280;
    private int _rendererPixelHeight = 720;
    private double _rendererViewportLeftDip = 8;
    private double _rendererViewportWidthDip = 1272;
    private double _rendererViewportHeightDip = 712;
    private double _nativePointerScreenX;
    private double _nativePointerScreenY;
    private int _nativePointerButtons;
    private int _nativePointerMovePending;
    private int _renderMetricsDispatchPending;
    private bool _openGlAvailable;
    private int _graphicsShutdownState; // 0=normal, 1=waiting for context callback, 2=GL released, 3=timeout fallback
    private readonly EmergencyPerformanceGuard _emergencyPerformanceGuard = new();
    private bool _emergencyQualityFallbackActive;
    private bool _renderSkyEnabled = true;
    private bool _renderVoidEnabled = true;
    private bool _renderFloorEnabled = true;
    private bool _renderGridEnabled = true;
    private bool _renderChunksEnabled = true;
    private bool _gridRegionCacheEnabled = true;
    private bool _pixelCrispUpscalingEnabled = true;
    private bool _greedyMeshingEnabled = true;
    private bool _blockFaceCullingEnabled = true;
    private bool _blockAmbientOcclusionEnabled = true;
    private bool _blockSunlightShadingEnabled;
    private bool _blockAtmosphericFadeEnabled;
    private bool _nearestBlockTexturesEnabled = true;
    private bool _microvoxelLodEnabled = true;
    private bool _renderParticlesEnabled = true;
    private bool _renderEditorOverlaysEnabled = true;
    private bool _adaptiveMeshWorkersEnabled = true;
    private bool _emergencyFallbackEnabled;
    private int _memoryBudgetGb = 2;
    private string _graphicsPreset = "Low";
    private bool _graphicsPresetInitialized;
    private double _measuredFps;
    private int _glAtlasRevision = 1;
    private BlockDefinition? _pendingColorBlock;
    private Color _pendingBlockColor = Colors.White;
    private int _glUploadedAtlasRevision = -1;

    private string AppDataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoxelForge");
    private string AutosavePath => Path.Combine(AppDataFolder, "autosave.json");
    private string SettingsPath => Path.Combine(AppDataFolder, "settings.json");
    private string QuickAccessPath => Path.Combine(AppDataFolder, "quick-access.json");
    private string StructuresFolder => Path.Combine(AppDataFolder, "Structures");
    private string WaypointsPath => Path.Combine(AppDataFolder, "waypoints.json");

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(ref NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    private static extern bool ReleaseClipCursor(IntPtr rect);

    public MainWindow()
    {
        _materials = new(_blocks);
        _voxels = new(_materials);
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
        _renderBackend = new VoxelOpenGlRenderer(_performancePhases);
        _renderCoordinator = new RenderBackendCoordinator(_renderBackend);
        _renderHost = new OpenTkRenderHost(_renderCoordinator);
        _renderHost.ContextReady += RenderHost_ContextReady;
        _renderHost.FramebufferResized += RenderHost_FramebufferResized;
        _renderHost.PointerButtonChanged += RenderHost_PointerButtonChanged;
        _renderHost.PointerMoved += RenderHost_PointerMoved;
        _renderHost.PointerWheel += RenderHost_PointerWheel;
        _renderHost.MenuToggleRequested += RenderHost_MenuToggleRequested;
        _renderHost.FrameRendered += RenderHost_FrameRendered;
        GuiPanel.IsVisibleChanged += (_, _) => UpdateNativeRendererBounds();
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
        Deactivated += (_, _) => SaveUserSettingsNow();
        Closing += (_, _) => SaveUserSettingsNow();
        Closed += (_, _) => { _settingsSaveTimer.Stop(); _skyTimeUiTimer.Stop(); _skyAnimationTimer.Stop(); };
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
            () => _isInteractive && !_interactiveMenuOpen && IsActive,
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
        SourceInitialized += (_, _) => InitializeRawMouseInput();
        StructuresListBox.ItemsSource = _structures;
        BlockPaletteGrid.PreviewMouseWheel += BlockPalette_PreviewMouseWheel;
        WaypointsListBox.ItemsSource = _waypoints;
        OpenGlViewport.SizeChanged += (_, _) =>
        {
            if (GuiPanel is not null)
                GuiPanel.Width = Math.Clamp(ActualWidth <= 700 ? ActualWidth - 24 : 380, 280, 420);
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
        StateChanged += (_, _) => UpdateNativeRendererVisibility();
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

    private async void InitializeEditorAfterFirstPaint()
    {
        if (_editorInitializationStarted || _renderShutdown.IsCancellationRequested) return;
        _editorInitializationStarted = true;
        LoadQuickAccess();
        InitializeWorldLibrary();
        LoadStructures();
        LoadWaypoints();
        InitializeWorldView();

        ProjectDto? autosave = await ReadAutosaveAsync();
        if (autosave is null && File.Exists(WorldFilePath(_activeWorldId)))
        {
            try { autosave = await Task.Run(() => ReadProjectFile(WorldFilePath(_activeWorldId))); } catch { }
        }
        if (_renderShutdown.IsCancellationRequested) return;
        bool restored = false;
        if (autosave is not null)
        {
            try
            {
                ApplyProjectDto(autosave);
                AutoSaveStatus.Text = "Restored last autosave";
                restored = true;
            }
            catch { }
        }
        if (!restored)
        {
            _autosaveChunkFiles = null;
            _voxels.Clear();
            _smallVoxels.Clear();
            _collisionOccupancy.Clear();
            CreateStarterBuild();
            RebuildWorldVisuals();
        }

        // World autosaves carry legacy UI preferences; the user-level settings file
        // must take precedence so preferences survive changing or restoring worlds.
        LoadUserSettings();
        MemoryBudget.ConfigureMemoryLimit(_memoryBudgetGb);
        UpdateFramePacingSettings();
        SyncUiFromState();
        UpdateSelectionInfo();
        UpdateStats();
        RenderQuickAccess();
        PopulateBlockPalette();
        OpenMenuSection(_activeTab);
        _editorStateInitialized = true;
        // Position the camera from the loaded world before choosing the first
        // streaming priority. This ensures the initial chunks are queued nearby.
        ResetCamera();
        UpdateChunkVisibility(true);
        UpdatePreview(GetCurrentRendererPointerPosition(), minimumIntervalMilliseconds: 0);
        UpdateViewportHudVisibility();
        UpdateSelectionInfo();
        if (_autosaveChunkFiles is not null) _voxels.AcknowledgeAllChanges();
        try { await SaveActiveWorldSnapshotAsync(); } catch { }
        _autosaveTimer.Start();
        InitializePositionalAudio();
    }

    private static List<BlockDefinition> CreateBlockRegistry()
    {
        var list = new List<BlockDefinition>();
        list.Add(CreateTexturedBlock("grass_block", "Grass Block", "terrain", "classic", Color.FromRgb(94, 157, 52)));
        list.Add(CreateTexturedBlock("stone", "Stone", "terrain", "stone", Color.FromRgb(146, 151, 158)));

        var dirt = new BlockDefinition("dirt", "Dirt", "terrain", Color.FromRgb(134, 96, 67));
        dirt.Texture = dirt.TopTexture = dirt.SideTexture = dirt.BottomTexture = BlockTextureLibrary.Get("classic", "bottom");
        list.Add(dirt);
        AddBlock(list, "sand", "Sand", "terrain", "#d8c47a", "sand");
        AddBlock(list, "sandstone", "Sandstone", "terrain", "#d6c18b", "sandstone");
        AddBlock(list, "cobblestone", "Cobblestone", "terrain", "#777b7d", "cobblestone");
        AddBlock(list, "andesite", "Andesite", "terrain", "#858989", "andesite");
        AddBlock(list, "diorite", "Diorite", "terrain", "#c8c7c0", "diorite");
        AddBlock(list, "granite", "Granite", "terrain", "#ad8177", "granite");
        AddBlock(list, "snow_block", "Snow", "terrain", "#eff5fa", "snow");
        AddBlock(list, "red_sand", "Red Sand", "terrain", "#bd6639", "red_sand");

        var colors = new (string Id, string Name, string Hex)[]
        {
            ("white", "White", "#e9ecec"), ("light_gray", "Light Gray", "#8e8e86"),
            ("gray", "Gray", "#3e4447"), ("black", "Black", "#1d1d21"),
            ("brown", "Brown", "#724728"), ("red", "Red", "#a12722"),
            ("orange", "Orange", "#f07613"), ("yellow", "Yellow", "#f8c627"),
            ("lime", "Lime", "#70b919"), ("green", "Green", "#546d1b"),
            ("cyan", "Cyan", "#158991"), ("light_blue", "Light Blue", "#3ab3da"),
            ("blue", "Blue", "#35399d"), ("purple", "Purple", "#792aac"),
            ("magenta", "Magenta", "#bd44b3"), ("pink", "Pink", "#ed8dac")
        };
        foreach (var item in colors)
            AddBlock(list, $"{item.Id}_wool", $"{item.Name} Wool", "wool", item.Hex, "wool");
        foreach (var item in colors)
            AddBlock(list, $"{item.Id}_concrete", $"{item.Name} Concrete", "concrete", item.Hex, "concrete");

        // Append new IDs after every legacy block so saved voxel type indices
        // remain stable for worlds created by earlier VoxelForge versions.
        AddTexturedBlock(list, "meadow_grass_block", "Meadow Grass", "terrain", "meadow", Color.FromRgb(122, 190, 65));
        AddTexturedBlock(list, "frost_grass_block", "Frost Grass", "terrain", "frost", Color.FromRgb(181, 218, 211));
        AddTexturedBlock(list, "autumn_grass_block", "Autumn Grass", "terrain", "autumn", Color.FromRgb(205, 139, 43));
        AddTexturedBlock(list, "mycelium_block", "Mycelium", "terrain", "mycelium", Color.FromRgb(133, 112, 145));
        AddTexturedBlock(list, "slate", "Slate", "terrain", "slate", Color.FromRgb(83, 101, 119));
        AddTexturedBlock(list, "marble", "Marble", "terrain", "marble", Color.FromRgb(229, 226, 218));
        AddTexturedBlock(list, "limestone", "Limestone", "terrain", "limestone", Color.FromRgb(210, 198, 161));
        AddTexturedBlock(list, "moonstone", "Moonstone", "terrain", "moonstone", Color.FromRgb(83, 84, 143));
        AddColorBlock(list, "plain_color", "Plain", "plain");
        AddColorBlock(list, "speckle_color", "Speckle", "speckle");
        AddColorBlock(list, "bricks_color", "Bricks", "bricks");
        AddColorBlock(list, "tiles_color", "Tiles", "tiles");
        AddColorBlock(list, "weave_color", "Weave", "weave");
        return list;
    }

    private static void AddColorBlock(List<BlockDefinition> list, string id, string name, string family)
    {
        var block = new BlockDefinition(id, name, "color", Colors.White);
        block.OriginalTopTexture = BlockTextureLibrary.Get(family, "top");
        block.OriginalSideTexture = BlockTextureLibrary.Get(family, "side");
        block.OriginalBottomTexture = BlockTextureLibrary.Get(family, "bottom");
        block.TopTexture = block.OriginalTopTexture;
        block.SideTexture = block.OriginalSideTexture;
        block.BottomTexture = block.OriginalBottomTexture;
        block.Texture = block.SideTexture;
        list.Add(block);
    }

    private static void AddTexturedBlock(List<BlockDefinition> list, string id, string name, string category, string family, Color color) =>
        list.Add(CreateTexturedBlock(id, name, category, family, color));

    private static BlockDefinition CreateTexturedBlock(string id, string name, string category, string family, Color color)
    {
        var block = new BlockDefinition(id, name, category, color);
        block.TopTexture = BlockTextureLibrary.Get(family, "top");
        block.SideTexture = BlockTextureLibrary.Get(family, "side");
        block.BottomTexture = BlockTextureLibrary.Get(family, "bottom");
        block.Texture = block.SideTexture;
        block.OriginalTopTexture = block.TopTexture;
        block.OriginalSideTexture = block.SideTexture;
        block.OriginalBottomTexture = block.BottomTexture;
        return block;
    }

    private static void AddBlock(List<BlockDefinition> list, string id, string name, string category, string baseHex, string textureType)
    {
        var color = ParseHexColor(baseHex);
        var block = new BlockDefinition(id, name, category, color);
        block.Texture = MakeTexture(textureType, baseHex);
        block.TopTexture = block.SideTexture = block.BottomTexture = block.Texture;
        list.Add(block);
    }


    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private sealed class BlockDefinition(string id, string name, string category, Color color)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public string Category { get; } = category;
        public Color Color { get; set; } = color;
        public string ColorSourceId { get; set; } = id;
        public BitmapSource? Texture { get; set; }
        public BitmapSource? OriginalTopTexture { get; set; }
        public BitmapSource? OriginalSideTexture { get; set; }
        public BitmapSource? OriginalBottomTexture { get; set; }
        public BitmapSource? TopTexture { get; set; }
        public BitmapSource? SideTexture { get; set; }
        public BitmapSource? BottomTexture { get; set; }
        public bool IsCustom { get; set; }
        public bool[]? CustomShapeVoxels { get; set; }
        public byte[]? CustomShapeMaterials { get; set; }
        public string[]? CustomShapeColorIds { get; set; }
        public bool IsDeleted { get; set; }
        public override string ToString() => Name;
    }

    private readonly record struct RenderChunkKey(int X, int Y, int Z);

    private readonly record struct SkylightHeightSnapshot(
        int[] SurfaceHeights, int MinX, int MinZ, int SizeX, int SizeZ)
    {
        public int GetSurfaceHeight(int x, int z)
        {
            int sx = x - MinX, sz = z - MinZ;
            if ((uint)sx >= (uint)SizeX || (uint)sz >= (uint)SizeZ)
                return -1;
            return SurfaceHeights[sx + SizeX * sz];
        }
    }

    private readonly struct GreedyQuad
    {
        private readonly Point3D _p0, _p1, _p2, _p3;
        private readonly Point _uv0, _uv1, _uv2, _uv3;
        public Vector3D Normal { get; }

        public GreedyQuad(Point3D p0, Point3D p1, Point3D p2, Point3D p3, Vector3D normal,
            Point uv0, Point uv1, Point uv2, Point uv3)
        {
            _p0 = p0; _p1 = p1; _p2 = p2; _p3 = p3; Normal = normal;
            _uv0 = uv0; _uv1 = uv1; _uv2 = uv2; _uv3 = uv3;
        }

        public Point3D GetPoint(int index) => index switch
        {
            0 => _p0, 1 => _p1, 2 => _p2, _ => _p3
        };

        public Point GetUv(int index) => index switch
        {
            0 => _uv0, 1 => _uv1, 2 => _uv2, _ => _uv3
        };
    }

    private readonly record struct BlockCellSnapshot(Cell Cell, string BlockId);
    private readonly record struct BlockAttributeState(bool LightEnabled, int LightRange);
    private readonly record struct BlockLightSource(Cell Cell, int Range);
    private readonly record struct SmallBlockSnapshot(MicroCell Cell, string BlockId);
    private readonly record struct MicroCell(int X, int Y, int Z);
    private readonly record struct SurfaceKey(int TextureLayer, int Face, int Plane, int SunlightBucket, byte BlockLightBucket);
    private readonly record struct FaceCell(int U, int V);
    private readonly record struct Ray3D(Point3D Origin, Vector3D Direction);
    private sealed record HitInfo(Cell Cell, Vector3D Normal, Point3D Point, bool IsFloor, double Distance, MicroCell? SmallCell = null);
    private sealed class BlockDto { public int X { get; set; } public int Y { get; set; } public int Z { get; set; } public string Id { get; set; } = ""; }
    private sealed class SmallBlockDto { public int X { get; set; } public int Y { get; set; } public int Z { get; set; } public string Id { get; set; } = ""; }
    private sealed class BlockAttributeDto { public int X { get; set; } public int Y { get; set; } public int Z { get; set; } public bool LightEnabled { get; set; } public int LightRange { get; set; } = 6; }
    private sealed class ColorBlockTintDto { public string Id { get; set; } = ""; public int R { get; set; } = 255; public int G { get; set; } = 255; public int B { get; set; } = 255; }
    private sealed class CustomColorBlockDto { public string Id { get; set; } = ""; public string SourceId { get; set; } = ""; public int R { get; set; } = 255; public int G { get; set; } = 255; public int B { get; set; } = 255; }
    private sealed class CustomTextureBlockDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "Custom Block";
        public string TopPixels { get; set; } = "";
        public string MiddlePixels { get; set; } = "";
        public string BottomPixels { get; set; } = "";
        public string ShapeBits { get; set; } = "";
        public string ShapeMaterials { get; set; } = "";
        public List<string> ShapeColors { get; set; } = [];
    }
    private sealed class ProjectDto
    {
        public int ChunkCount { get; set; } = 1;
        public List<BlockDto> Blocks { get; set; } = [];
        public List<SmallBlockDto> SmallBlocks { get; set; } = [];
        public List<BlockAttributeDto> BlockAttributes { get; set; } = [];
        public List<ColorBlockTintDto> ColorBlockTints { get; set; } = [];
        public List<CustomColorBlockDto> CustomColorBlocks { get; set; } = [];
        public List<CustomTextureBlockDto> CustomTextureBlocks { get; set; } = [];
        public string SelectedBlockId { get; set; } = "grass_block";
        public string BrushMode { get; set; } = "Vanilla";
        public string DrawingPlane { get; set; } = "Floor";
        public string BrushShape { get; set; } = "Cube";
        public int BrushSize { get; set; } = 1;
        public string BuildSpeed { get; set; } = "normal";
        public string PlaceSpeed { get; set; } = "normal";
        public bool MirrorX { get; set; }
        public bool MirrorY { get; set; }
        public bool ConnectedBlocks { get; set; }
        public Cell? SelectionA { get; set; }
        public Cell? SelectionB { get; set; }
        public bool SelectionVisible { get; set; } = true;
        public double MoveSpeed { get; set; } = 1;
        public double MouseSensitivity { get; set; } = 1;
        public int MouseSensitivityScaleVersion { get; set; }
        public double FieldOfView { get; set; } = 70;
        public double BlockRange { get; set; } = 6;
        public bool InfiniteRange { get; set; }
        public bool NoClip { get; set; }
        public bool TwoDMode { get; set; }
        public bool PlaceSounds { get; set; } = true;
        public bool BreakSounds { get; set; } = true;
        public bool Particles { get; set; } = true;
        public double EffectsVolume { get; set; } = 0.6;
        public double[] CameraEye { get; set; } = [8, 5, 28];
        public double Yaw { get; set; } = 0.78;
        public double Pitch { get; set; } = 0.48;
        public List<string> Favorites { get; set; } = [];
        public List<string> Recent { get; set; } = [];
        public string ActiveTab { get; set; } = "blocks";
        public string ExportName { get; set; } = "my_chunk_build";
    }
    private sealed class UserSettingsDto
    {
        public int ChunkCount { get; set; } = 1;
        public string SelectedBlockId { get; set; } = "grass_block";
        public string BrushMode { get; set; } = "Vanilla";
        public string EditorMode { get; set; } = "";
        public bool SelectionModeEnabled { get; set; }
        public string DrawingPlane { get; set; } = "Floor";
        public string BrushShape { get; set; } = "Cube";
        public int BrushSize { get; set; } = 1;
        public string BuildSpeed { get; set; } = "normal";
        public string PlaceSpeed { get; set; } = "normal";
        public bool MirrorX { get; set; }
        public bool MirrorY { get; set; }
        public bool ConnectedBlocks { get; set; }
        public double MoveSpeed { get; set; } = 1;
        public double MouseSensitivity { get; set; } = 1;
        public int MouseSensitivityScaleVersion { get; set; }
        public double FieldOfView { get; set; } = 70;
        public double BlockRange { get; set; } = 6;
        public bool InfiniteRange { get; set; }
        public bool NoClip { get; set; }
        public bool TwoDMode { get; set; }
        public bool PlaceSounds { get; set; } = true;
        public bool BreakSounds { get; set; } = true;
        public bool Particles { get; set; } = true;
        public double EffectsVolume { get; set; } = 0.6;
        public bool IsPinned { get; set; }
        public string ActiveTab { get; set; } = "blocks";
        public string ActiveWorldId { get; set; } = "";
        public int MaxFrameRate { get; set; } = 60;
        public int AntiAliasingSamples { get; set; }
        public double RenderDistanceBlocks { get; set; } = DefaultRenderDistance;
        public int VerticalRenderDistanceChunks { get; set; } = DefaultVerticalRenderDistanceChunks;
        public double RenderResolutionScale { get; set; } = 1.0;
        public int RenderScaleMigrationVersion { get; set; }
        public int VisualQualityMigrationVersion { get; set; }
        public int SkylightLightingVersion { get; set; }
        public bool ShowEditorGrid { get; set; } = true;
        public int GridDetail { get; set; } = 2;
        public bool RenderSkyEnabled { get; set; } = true;
        public bool RenderVoidEnabled { get; set; } = true;
        public bool RenderFloorEnabled { get; set; } = true;
        public bool RenderGridEnabled { get; set; } = true;
        public bool RenderChunksEnabled { get; set; } = true;
        public bool GridRegionCacheEnabled { get; set; } = true;
        public bool PixelCrispUpscalingEnabled { get; set; } = true;
        public bool GreedyMeshingEnabled { get; set; } = true;
        public bool BlockFaceCullingEnabled { get; set; } = true;
        public bool BlockAmbientOcclusionEnabled { get; set; } = true;
        public bool BlockSunlightShadingEnabled { get; set; } = true;
        public bool BlockAtmosphericFadeEnabled { get; set; }
        public bool NearestBlockTexturesEnabled { get; set; } = true;
        public bool MicrovoxelLodEnabled { get; set; } = true;
        public bool RenderParticlesEnabled { get; set; } = true;
        public bool RenderEditorOverlaysEnabled { get; set; } = true;
        public bool AdaptiveMeshWorkersEnabled { get; set; } = true;
        public bool EmergencyFallbackEnabled { get; set; }
        public string GraphicsPreset { get; set; } = "";
        public int MemoryBudgetGb { get; set; } = 2;
        public double? SkyTime { get; set; }
        public double? SkyTimeSpeed { get; set; }
    }
    private sealed class QuickAccessDto { public List<string> Favorites { get; set; } = []; public List<string> Recent { get; set; } = []; }
    private sealed record SelectionHandleDescriptor(string Kind, string Axis, Point3D Origin, Point3D Start, Point3D End, double Scale);
    private sealed record SelectionHandleHit(string Kind, string Axis, int Side, Vector ScreenAxis, double AxisLengthSquared);
    private sealed class SelectionDragState
    {
        public string Kind { get; set; } = "";
        public string Axis { get; set; } = "";
        public int Side { get; set; }
        public Cell StartA { get; set; }
        public Cell StartB { get; set; }
        public Point StartPoint { get; set; }
        public Vector ScreenAxis { get; set; }
        public double AxisLengthSquared { get; set; }
        public Vector ScreenXAxis { get; set; }
        public Vector ScreenZAxis { get; set; }
        public double ScreenBasisDeterminant { get; set; }
    }

    private sealed class StructureRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Structure";
        public int[] Size { get; set; } = [1, 1, 1];
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public List<string?>? Blocks { get; set; }
        public List<string> Palette { get; set; } = [];
        public List<StructureRun> Runs { get; set; } = [];
        public int BlockCount { get; set; }
        public DateTime SavedAt { get; set; } = DateTime.UtcNow;
        public string? FilePath { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public bool NeedsMigration { get; set; }
        public string Summary => $"{Size[0]} × {Size[1]} × {Size[2]}  ·  {BlockCount:N0} blocks";
    }
    private sealed class StructureRun
    {
        public int PaletteIndex { get; set; }
        public int Length { get; set; }
    }

    private sealed class WaypointRecord
    {
        public string Name { get; set; } = "Waypoint";
        public double X { get; set; } = 8; public double Y { get; set; } = 5; public double Z { get; set; } = 28;
        public double Yaw { get; set; } = 0.78; public double Pitch { get; set; } = 0.48; public double Distance { get; set; } = 25;
        public override string ToString() => Name;
    }

    private sealed class ParticleState
    {
        public Vector3D Position { get; set; }
        public Vector3D Velocity { get; set; }
        public Vector3D Rotation { get; set; }
        public Vector3D Spin { get; set; }
        public Color Color { get; set; }
        public double Size { get; set; }
        public double Age { get; set; }
        public double MaxLife { get; set; }
        public double Gravity { get; set; }
        public double Drag { get; set; }
        public bool IsEditAnimation { get; set; }
        public bool IsFadeIn { get; set; }
    }


}
