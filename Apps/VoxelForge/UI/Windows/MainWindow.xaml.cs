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
    private const int ChunkStreamDelayMilliseconds = 120;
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
    private static readonly Color PreviewValidColor = Color.FromArgb(96, 34, 197, 94);
    private static readonly Color PreviewWarningColor = Color.FromArgb(112, 245, 158, 11);
    private static readonly Color PreviewInvalidColor = Color.FromArgb(112, 220, 38, 38);
    private static readonly Color PreviewBreakTargetColor = Color.FromArgb(76, 59, 130, 246);
    private static readonly SolidColorBrush PlacementHintValidBackground = CreateFrozenBrush(Color.FromArgb(232, 240, 253, 244));
    private static readonly SolidColorBrush PlacementHintWarningBackground = CreateFrozenBrush(Color.FromArgb(238, 255, 251, 235));
    private static readonly SolidColorBrush PlacementHintBlockedBackground = CreateFrozenBrush(Color.FromArgb(238, 254, 242, 242));
    private static readonly SolidColorBrush PlacementHintValidBorder = CreateFrozenBrush(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush PlacementHintWarningBorder = CreateFrozenBrush(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush PlacementHintBlockedBorder = CreateFrozenBrush(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush PlacementHintValidText = CreateFrozenBrush(Color.FromRgb(22, 101, 52));
    private static readonly SolidColorBrush PlacementHintWarningText = CreateFrozenBrush(Color.FromRgb(146, 64, 14));
    private static readonly SolidColorBrush PlacementHintBlockedText = CreateFrozenBrush(Color.FromRgb(153, 27, 27));


    private readonly List<BlockDefinition> _blocks = CreateBlockRegistry();
    private readonly RleVoxelDictionary _voxels;
    private readonly CollisionOccupancyMap _collisionOccupancy = new();
    // Microvoxels use integer coordinates at 1/16 of a normal block per axis.
    // Minecraft structure exports intentionally continue to serialize only _voxels.
    private readonly Dictionary<MicroCell, BlockDefinition> _smallVoxels = new();
    private readonly Dictionary<string, int> _blockLayerBases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<UIElement>> _paletteElementCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<BlockDefinition>> _paletteBlocksCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<BitmapSource, ImageBrush> _pixelPreviewBrushCache = new();
    private readonly Dictionary<RenderChunkKey, HashSet<Cell>> _cellsByChunk = new();
    private readonly Dictionary<RenderChunkKey, HashSet<MicroCell>> _smallCellsByChunk = new();
    private readonly Dictionary<RenderChunkKey, long> _chunkBuildVersions = new();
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
    private DateTime _lastPreviewBuild = DateTime.MinValue;
    private DateTime _lastEditTick = DateTime.UtcNow;
    private readonly ObservableCollection<StructureRecord> _structures = new();
    private readonly ObservableCollection<WaypointRecord> _waypoints = new();
    private readonly HashSet<string> _favoriteIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _recentIds = new();
    private readonly Stack<RleVoxelDictionary.Snapshot> _undo = new();
    private readonly Stack<RleVoxelDictionary.Snapshot> _redo = new();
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
    private bool _updatingSkyTimeUi;
    private SystemResourceMonitor? _systemResourceMonitor;
    private PerformancePhaseSnapshot _lastPerformancePhaseWindow;
    private DateTime _lastPerformancePhaseWindowUtc;
    private readonly DispatcherTimer _orbitCameraUpdateTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
    private bool _orbitCameraUpdatePending;
    private int _viewportInvalidationPending;
    private int _compositionFrameLoopActive;
    private int _compositionFrameAccumulator;
    private int _compositionFrameRenderAllowed;
    private TimeSpan _lastCompositionRenderingTime = TimeSpan.MinValue;
    private TimeSpan _lastCompositionFrameDispatchTime = TimeSpan.MinValue;
    private RawMouseInputService _rawMouseInput = null!;
    private PlayerSimulationService _playerSimulation = null!;
    private bool _cursorClipped;
    private long _lastInteractiveInputTimestamp;
    private bool _verticalSyncEnabled = true;
    private int _lastAppliedSwapInterval = int.MinValue;
    private int _maxFrameRate = 0;
    private int _displayRefreshRate = 60;
    private bool _displayRefreshRateInitialized;
    private int _antiAliasingSamples;
    private int _activeAntiAliasingSamples;
    private bool _softwareGpuWarningShown;
    private double _renderDistanceBlocks = DefaultRenderDistance;
    private int RenderDistanceChunks => MemoryBudget.ClampRadius(Math.Clamp(
        (int)Math.Round(_renderDistanceBlocks / RenderChunkSize),
        MinRenderDistanceChunks, MaxRenderDistanceChunks), MinRenderDistanceChunks);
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
    private string? _currentProjectPath;
    private string _resourcePackName = "Built-in textures";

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
    private long _nextChunkStreamDispatchTimestamp;
    private readonly IVoxelRenderBackend _renderBackend;
    private readonly RenderBackendCoordinator _renderCoordinator;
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
    private bool _renderParticlesEnabled = true;
    private bool _renderEditorOverlaysEnabled = true;
    private bool _adaptiveMeshWorkersEnabled = true;
    private bool _emergencyFallbackEnabled;
    private int _memoryBudgetGb = 2;
    private string _graphicsPreset = "Medium";
    private bool _graphicsPresetInitialized;
    private double _measuredFps;
    private int _glAtlasRevision = 1;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeDevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion;
        public ushort DriverVersion;
        public ushort Size;
        public ushort DriverExtra;
        public uint Fields;
        public int PositionX;
        public int PositionY;
        public uint DisplayOrientation;
        public uint DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel;
        public uint PelsWidth;
        public uint PelsHeight;
        public uint DisplayFlags;
        public uint DisplayFrequency;
        public uint IcmMethod;
        public uint IcmIntent;
        public uint MediaType;
        public uint DitherType;
        public uint Reserved1;
        public uint Reserved2;
        public uint PanningWidth;
        public uint PanningHeight;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNumber, ref NativeDevMode devMode);

    private const uint MonitorDefaultToNearest = 2;
    private const int EnumCurrentSettings = -1;

    public MainWindow()
    {
        _voxels = new(_blocks);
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
        InitializeBenchmarkSuite();
        _performanceDiagnostics = new PerformanceDiagnosticsTracker(_performancePhases);
        _performanceDiagnostics.PhaseWindowCompleted += OnPerformancePhaseWindowCompleted;
        _renderBackend = new VoxelOpenGlRenderer(_performancePhases);
        _renderCoordinator = new RenderBackendCoordinator(_renderBackend);
        LayoutUpdated += (_, _) =>
        {
            if (_benchmarkRunning)
                _performancePhases.RecordLayoutUpdated();
        };
        _workerSchedulerWindowTimer.Tick += WorkerSchedulerWindowTimer_Tick;
        _resourceMetricsTimer.Tick += ResourceMetricsTimer_Tick;
        _settingsSaveTimer.Tick += (_, _) => SaveUserSettingsNow();
        _statusToastTimer.Tick += (_, _) =>
        {
            _statusToastTimer.Stop();
            StatusToast.Visibility = Visibility.Collapsed;
        };
        _skyTimeUiTimer.Tick += SkyTimeUiTimer_Tick;
        _skyTimeUiTimer.Start();
        Closed += (_, _) => _skyTimeUiTimer.Stop();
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
            () => { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdateCursorClip)); },
            () => Interlocked.Exchange(ref _lastInteractiveInputTimestamp, System.Diagnostics.Stopwatch.GetTimestamp()),
            _pendingRawMouse);
        // Load saved rendering preferences before creating the fixed OpenGL context.
        LoadUserSettings();
        MemoryBudget.ConfigureMemoryLimit(_memoryBudgetGb);
        if (!_graphicsPresetInitialized)
            ApplyGraphicsPreset(saveSettings: false);

        int requestedSamples = MemoryBudget.ClampSamples(_antiAliasingSamples);
        _activeAntiAliasingSamples = 0;
        int[] sampleAttempts = requestedSamples switch
        {
            >= 8 => [8, 4, 2, 0],
            >= 4 => [4, 2, 0],
            >= 2 => [2, 0],
            _ => [0]
        };
        Exception? lastContextError = null;
        foreach (int sampleCount in sampleAttempts)
        {
            try
            {
                OpenGlViewport.Start(new OpenTK.Wpf.GLWpfControlSettings
                {
                    MajorVersion = 3,
                    MinorVersion = 3,
                    Samples = sampleCount,
                    RenderContinuously = false
                });
                _activeAntiAliasingSamples = sampleCount;
                _openGlAvailable = true;
                if (sampleCount != requestedSamples)
                {
                    StatusToastText.Text = $"Graphics compatibility fallback: requested {requestedSamples}× MSAA, active context uses {sampleCount}× for this session. Your saved MSAA preference remains {requestedSamples}×.";
                    StatusToast.Visibility = Visibility.Visible;
                }
                break;
            }
            catch (Exception ex)
            {
                lastContextError = ex;
            }
        }
        if (!_openGlAvailable)
        {
            StatusToastText.Text = $"VoxelForge requires an OpenGL 3.3 core-capable driver. Context creation failed: {lastContextError?.Message ?? "unknown graphics error"}";
            StatusToast.Visibility = Visibility.Visible;
        }
        _renderBackend.RenderWorkReady += RenderBackend_RenderWorkReady;
        SourceInitialized += (_, _) => InitializeRawMouseInput();
        StructuresListBox.ItemsSource = _structures;
        BlockPaletteGrid.PreviewMouseWheel += BlockPalette_PreviewMouseWheel;
        WaypointsListBox.ItemsSource = _waypoints;
        OpenGlViewport.SizeChanged += (_, _) =>
        {
            _renderBackend.NotifyViewportResized();
            UpdateCamera();
            if (_editorStateInitialized) UpdateChunkVisibility(true);
            UpdateCursorClip();
        };
        LocationChanged += (_, _) =>
        {
            UpdateCursorClip();
            UpdateFramePacingSettings();
        };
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
        _autosaveTimer.Tick += AutosaveTimer_Tick;
        _particleTimer.Tick += ParticleTimer_Tick;
        Deactivated += (_, _) =>
        {
            StopViewportCompositionLoop();
            StopMovementFrames();
            _pendingRawMouse.Clear();
            _rawMouseInput.ResetAbsolutePositions();
            ReleaseCursorClip();
            Mouse.OverrideCursor = null;
        };
        Activated += (_, _) =>
        {
            StartViewportCompositionLoop();
            if (_isInteractive && !_interactiveMenuOpen)
            {
                _pendingRawMouse.Clear();
                _rawMouseInput.ResetAbsolutePositions();
                Mouse.OverrideCursor = Cursors.None;
                OpenGlViewport.Focus();
                Mouse.Capture(OpenGlViewport, CaptureMode.Element);
                _lastMouse = Mouse.GetPosition(OpenGlViewport);
                UpdateCursorClip();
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
            StartViewportCompositionLoop();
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
        LoadStructures();
        LoadWaypoints();
        InitializeWorldView();

        ProjectDto? autosave = await ReadAutosaveAsync();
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
            _voxels.Clear();
            _smallVoxels.Clear();
            _collisionOccupancy.Clear();
            CreateStarterBuild();
            RebuildWorldVisuals();
        }

        SyncUiFromState();
        UpdateSelectionInfo();
        UpdateStats();
        RenderQuickAccess();
        PopulateBlockPalette();
        OpenMenuSection(_activeTab);
        _editorStateInitialized = true;
        UpdateViewportHudVisibility();
        UpdateSelectionInfo();
        _autosaveTimer.Start();
        InitializePositionalAudio();
    }

    private static List<BlockDefinition> CreateBlockRegistry()
    {
        var list = new List<BlockDefinition>();
        var grass = new BlockDefinition("grass_block", "Grass Block", "terrain", Color.FromRgb(94, 157, 52));
        grass.TopTexture = MakeTexture("grass_top", "#5e9d34");
        grass.SideTexture = MakeTexture("grass_side", "#5e9d34");
        grass.BottomTexture = MakeTexture("dirt", "#866043");
        grass.Texture = grass.SideTexture;
        list.Add(grass);

        AddBlock(list, "stone", "Stone", "terrain", "#7e7e7e", "stone");
        AddBlock(list, "dirt", "Dirt", "terrain", "#866043", "dirt");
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
        return list;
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
        public string Name { get; } = name;
        public string Category { get; } = category;
        public Color Color { get; } = color;
        public BitmapSource? Texture { get; set; }
        public BitmapSource? TopTexture { get; set; }
        public BitmapSource? SideTexture { get; set; }
        public BitmapSource? BottomTexture { get; set; }
        public override string ToString() => Name;
    }

    private readonly record struct RenderChunkKey(int X, int Y, int Z);

    private readonly record struct SunlightOccupancySnapshot(
        byte[] Data, int MinX, int MinY, int MinZ, int SizeX, int SizeY, int SizeZ)
    {
        public bool Contains(int x, int y, int z)
        {
            int sx = x - MinX, sy = y - MinY, sz = z - MinZ;
            if ((uint)sx >= (uint)SizeX || (uint)sy >= (uint)SizeY || (uint)sz >= (uint)SizeZ)
                return false;
            return Data[sx + SizeX * (sy + SizeY * sz)] != 0;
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
    private readonly record struct SmallBlockSnapshot(MicroCell Cell, string BlockId);
    private readonly record struct MicroCell(int X, int Y, int Z);
    private readonly record struct SurfaceKey(string BlockId, int Face, int Plane, int SunlightBucket);
    private readonly record struct FaceCell(int U, int V);
    private readonly record struct Ray3D(Point3D Origin, Vector3D Direction);
    private sealed record HitInfo(Cell Cell, Vector3D Normal, Point3D Point, bool IsFloor, double Distance, MicroCell? SmallCell = null);
    private sealed class BlockDto { public int X { get; set; } public int Y { get; set; } public int Z { get; set; } public string Id { get; set; } = ""; }
    private sealed class ProjectDto
    {
        public int ChunkCount { get; set; } = 1;
        public List<BlockDto> Blocks { get; set; } = [];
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
        public bool VerticalSyncEnabled { get; set; } = true;
        public int MaxFrameRate { get; set; } = 60;
        public int AntiAliasingSamples { get; set; }
        public double RenderDistanceBlocks { get; set; } = DefaultRenderDistance;
        public double RenderResolutionScale { get; set; } = 1.0;
        public int RenderScaleMigrationVersion { get; set; }
        public int VisualQualityMigrationVersion { get; set; }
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
        public bool RenderParticlesEnabled { get; set; } = true;
        public bool RenderEditorOverlaysEnabled { get; set; } = true;
        public bool AdaptiveMeshWorkersEnabled { get; set; } = true;
        public bool EmergencyFallbackEnabled { get; set; }
        public string GraphicsPreset { get; set; } = "";
        public int MemoryBudgetGb { get; set; } = 2;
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
        public List<string?> Blocks { get; set; } = [];
        public int BlockCount { get; set; }
        public DateTime SavedAt { get; set; } = DateTime.UtcNow;
        public string? FilePath { get; set; }
        public string Summary => $"{Size[0]} × {Size[1]} × {Size[2]}  ·  {BlockCount:N0} blocks";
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

    private sealed class BedrockWriter : IDisposable
    {
        private readonly BinaryWriter _w; private readonly bool _leaveOpen;
        public BedrockWriter(Stream stream, bool leaveOpen = false) { _w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen); _leaveOpen = leaveOpen; }
        public void Byte(byte b) => _w.Write(b);
        public void Int(int v) => _w.Write(v);
        public void String(string s) { var data = Encoding.UTF8.GetBytes(s); _w.Write((ushort)data.Length); _w.Write(data); }
        public void NamedInt(string name, int value) { Byte(3); String(name); Int(value); }
        public void NamedString(string name, string value) { Byte(8); String(name); String(value); }
        public void NamedCompoundStart(string name) { Byte(10); String(name); }
        public void CompoundStart() => Byte(10);
        public void NamedListStart(string name, byte elementType, int count) { Byte(9); String(name); Byte(elementType); Int(count); }
        public void ListIntStart(int count) { Byte(9); Int(count); }
        public void NamedEnd() => Byte(0);
        public void Flush() => _w.Flush();
        public void Dispose() { if (!_leaveOpen) _w.Dispose(); }
    }

    private sealed class JavaNbtWriter : IDisposable
    {
        private readonly Stream _stream; private readonly bool _leaveOpen;
        public JavaNbtWriter(Stream stream, bool leaveOpen = false) { _stream = stream; _leaveOpen = leaveOpen; }
        public void Byte(byte value) => _stream.WriteByte(value);
        public void Int(int value)
        {
            Span<byte> b = stackalloc byte[4];
            b[0] = (byte)(value >> 24); b[1] = (byte)(value >> 16); b[2] = (byte)(value >> 8); b[3] = (byte)value;
            _stream.Write(b);
        }
        public void String(string value)
        {
            byte[] data = Encoding.UTF8.GetBytes(value);
            if (data.Length > ushort.MaxValue) throw new InvalidDataException("NBT string too long.");
            _stream.WriteByte((byte)(data.Length >> 8)); _stream.WriteByte((byte)data.Length); _stream.Write(data);
        }
        public void NamedInt(string name, int value) { Byte(3); String(name); Int(value); }
        public void NamedString(string name, string value) { Byte(8); String(name); String(value); }
        public void NamedIntList(string name, IReadOnlyList<int> values) { Byte(9); String(name); Byte(3); Int(values.Count); foreach (int value in values) Int(value); }
        public void NamedListHeader(string name, byte elementType, int count) { Byte(9); String(name); Byte(elementType); Int(count); }
        public void Flush() => _stream.Flush();
        public void Dispose() { if (!_leaveOpen) _stream.Dispose(); }
    }
}
