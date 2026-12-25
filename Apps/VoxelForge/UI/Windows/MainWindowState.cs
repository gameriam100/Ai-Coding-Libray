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
    private readonly VolumeGenerationGate _volumeGenerationGate = new();
    private VolumeGenerationLease? _activeVolumeGenerationLease;
    private VolumeGenerationCommitScope? _activeVolumeGenerationCommit;
    private VolumeGenerationMetrics? _activeVolumeGenerationMetrics;
    private readonly DispatcherTimer _volumeGenerationUiTimer =
        new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private long _volumeGenerationTotalPages;
    private long _volumeGenerationProcessedPages;
    private long _volumeGenerationLogicalPositions;
    private long _volumeGenerationCommittedBatches;
    private DateTime _volumeGenerationStartedUtc;
    private bool _isGeneratingVolume;
    private bool _volumeGenerationShutdownWaitInProgress;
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
    // The view mode selects camera and input controls only. Both views share the
    // same editor mode, block selection, placement queues, world, and undo history.
    private BuildViewMode _buildViewMode = BuildViewMode.Spectate;
    private bool _isInteractive
    {
        get => BuildViewModeRules.UsesPlayerMovement(_buildViewMode);
        set => _buildViewMode = value ? BuildViewMode.FirstPerson : BuildViewMode.Spectate;
    }
    // This is the first-person inventory/menu substate, not a third build mode.
    private bool _interactiveMenuOpen;
    private bool _movementTimerRunning;
    private CancellationTokenSource? _playerSimulationCts;
    private Task? _playerSimulationTask;
    private int _playerSimulationRevision;
    private bool _hasInteractiveCameraPose;
    private bool _isOrbiting;
    private bool _leftDragging;
    private bool _rightDragging;
    private readonly PointerButtonEventGate _pointerButtonEventGate = new();
    private bool _preservePointerButtonStateOnCaptureLoss;
    private bool _strokeUndoCaptured;
    private bool _infiniteRange;
    private bool _noClip;
    private bool _twoDMode;
    private bool _smallBlocksMode = false;
    private MicroCell? _lastSmallBreakCell;
    private MicroCell? _lastSmallPlaceCell;
    private readonly Stack<Dictionary<MicroCell, string>> _smallUndo = new();
    private readonly Stack<Dictionary<MicroCell, string>> _smallRedo = new();
    private readonly Stack<MicroVoxelRegionDescriptor[]> _compressedUndo = new();
    private readonly Stack<MicroVoxelRegionDescriptor[]> _compressedRedo = new();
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
    private long _lastAppliedCameraPoseSequence;
    private long _lastAppliedInputSequence;
    private long _lastBuildActionCameraSequence;
    internal long LastBuildActionCameraSequence => Volatile.Read(ref _lastBuildActionCameraSequence);
    private int _lastPhysicalPointerPressedMask;
    private int _lastMissingPointerReleaseMask;
    private long _lastPointerRecoveryTimestamp;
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
    // Physical release recovery needs the UI dispatcher; OS cursor clipping is
    // maintained independently by FirstPersonPointerLockController.
    private readonly DispatcherTimer _pointerButtonRecoveryTimer = new(DispatcherPriority.Input)
    {
        Interval = TimeSpan.FromMilliseconds(16)
    };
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
    private long _lastNativeRenderTimestamp;
    private long _lastDiagnosticsHudUpdateTimestamp;
    private int _fpsFrameCount;
    private DateTime _lastChangeTime = DateTime.UtcNow;
    private bool _autosaveDirty;
    private bool _autosaveInProgress;
    private int _autosaveRevision;
    private readonly AutosaveBatchGate _autosaveBatchGate = new();
    private readonly CancellationTokenSource _autosaveShutdown = new();
    private bool _autosaveDispatchPending;
    private bool _pointerAutosaveBatchActive;
    private bool _exitPersistenceDisabled;
    private Dictionary<string, string>? _autosaveChunkFiles;
    private string? _currentProjectPath;
    private ProjectDto? _worldBeforeBlockMaker;
    private bool _isBuildingCustomBlock;
    private Point3D _strokeLastCameraEye;
    private double _strokeVerticalMotionRemainder;
    private bool _strokeHasVerticalPlayerMotion;

    private readonly DispatcherTimer _editTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    // Periodic fallback retries dirty world data; edits also enqueue a save immediately.
    private readonly DispatcherTimer _autosaveTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _particleTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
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
    private FirstPersonPointerLockController _pointerLockController = null!;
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
    private int _applicationShutdownState; // 0=not started, 1=running, 2=completed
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

}
