using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;


internal readonly record struct ParticleInstance(float X, float Y, float Z, float Size, float R, float G, float B, float Alpha, float RotationX, float RotationY, float RotationZ);

internal readonly record struct RenderCameraState(
    Vector3 Position,
    Vector3 Forward,
    Vector3 Up,
    bool Orthographic,
    float FieldOfViewRadians,
    float OrthographicWidth,
    float NearPlane,
    float FarPlane);

internal readonly record struct RenderFrameSnapshot(
    TimeSpan Delta,
    RenderCameraState Camera,
    Vector2 GridAnchor,
    int PixelWidth,
    int PixelHeight,
    double RenderDistance,
    double VerticalRenderDistance,
    float RenderScale,
    RenderQualitySettings Quality,
    RenderOptimizationSettings Optimizations,
    bool CollectDiagnostics,
    bool CollectGpuDiagnostics,
    bool ShowCrosshair,
    int MotionScalePercent = 0,
    float MotionScaleFloor = 0.35f,
    int Samples = 0,
    double UploadMilliseconds = 2.5,
    bool InMotion = false,
    bool AfterIdle = false);

/// <summary>
/// Hardware accelerated OpenGL 3.3 renderer hosted by OpenTK native render window.
/// Chunk meshes are built on worker threads and uploaded only from the GL render callback.
/// </summary>
internal sealed partial class VoxelOpenGlRenderer : IVoxelRenderBackend
{
    private const int BytesPerVertex = PackedVoxelVertexBuilder.Stride;
    private const int ChunkRegionSize = 32;
    private const int TextureSize = 16;
    private const int WorldHeight = 300;
    private const float ChunkEdgeFadeWidth = 16f;
    private const int MaxChunkUploadsPerFrame = 16;
    private const long MaxChunkUploadBytesPerFrame = 4L * 1024L * 1024L;
    private const int MaxParticleInstances = 1024;
    private const int ParticleFloatsPerInstance = 11;

    // Stable per-chunk GPU buffers: meshes are replaced atomically after upload.
    private readonly Dictionary<(int X, int Y, int Z), ChunkGpuMesh> _chunks = new();
    private readonly GpuRangeAllocator _chunkVertexRanges = new();
    // Incrementally maintained sorted lists retain capacity during streaming.
    private readonly List<RenderChunkEntry> _residentChunks = new();
    private readonly List<RenderRegionEntry> _residentRegions = new();
    private readonly List<RenderRegionEntry> _frontToBackRegions = new();
    private Vector3 _regionSortCameraPosition;
    private readonly Comparison<RenderRegionEntry> _frontToBackRegionComparer;
    private int _chunkVao;
    private int _chunkVbo;
    private int _chunkEbo;
    private int _chunkVertexBufferCapacityBytes;
    private int _chunkIndexBufferCapacityBytes;
    private int[] _multiDrawCounts = Array.Empty<int>();
    private IntPtr[] _multiDrawOffsets = Array.Empty<IntPtr>();
    private int[] _multiDrawBaseVertices = Array.Empty<int>();
    private readonly object _commandSync = new();
    // Zero means the GPU command queues are empty. This lets idle frames avoid
    // taking the command lock merely to discover that there is nothing to upload.
    private int _pendingGpuWork;
    private int _residentChunkMeshCount;
    private long _residentChunkVertexCount;
    private long _residentChunkIndexCount;
    private long _residentChunkVertexBufferBytes;
    private long _residentChunkIndexBufferBytes;
    private int _lastChunkCandidateCount;
    private int _lastChunkResidentTestCount;
    private int _lastChunkDrawSubmissionCount;
    private readonly Dictionary<(int X, int Y, int Z), IndexedChunkMesh> _pendingChunkUploads = new();
    private readonly PendingRayVoxelUploadQueue<RayVoxelChunkData> _pendingRayVoxelUploads = new();
    private readonly HashSet<(int X, int Y, int Z)> _inFlightRayVoxelUploadKeys = new();
    private readonly HashSet<(int X, int Y, int Z)> _cancelledInFlightRayVoxelUploadKeys = new();
    private readonly HashSet<(int X, int Y, int Z)> _pendingChunkRemovals = new();
    // Reused by the GL render callback so idle frames do not allocate empty queue snapshots.
    private readonly KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh>[] _pendingUploadScratch =
        new KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh>[MaxChunkUploadsPerFrame];
    private readonly KeyValuePair<(int X, int Y, int Z), RayVoxelChunkData>[] _pendingRayVoxelUploadScratch =
        new KeyValuePair<(int X, int Y, int Z), RayVoxelChunkData>[MaxChunkUploadsPerFrame];
    private (int X, int Y, int Z)[] _pendingRemovalScratch = Array.Empty<(int X, int Y, int Z)>();
    private bool _clearChunksPending;

    private int _blockProgram;
    private int _blockOpaqueProgram;
    private int _opaqueModelViewProjectionLoc, _opaqueRegionTranslationLoc, _opaqueSunLoc;
    private int _opaqueAmbientLoc, _opaqueDirectLoc, _opaqueSunColorLoc, _opaqueCameraLoc, _opaqueAtlasLoc, _opaqueAtmosphereLoc;
    private SkyboxMesh? _skyboxMesh;
    private readonly object _skyTimeSync = new();
    private double? _pendingSkyTime;
    private double? _pendingSkyTimeSpeed;
    private int _lineProgram;
    private int _particleProgram;
    private int _particleVao;
    private int _particleCubeVbo;
    private int _particleInstanceVbo;
    private int _particleViewLoc, _particleProjectionLoc;
    private readonly ParticleInstance[] _particleInstances = new ParticleInstance[MaxParticleInstances];
    private readonly ParticleInstance[] _particleFrameSnapshot = new ParticleInstance[MaxParticleInstances];
    private int _particleInstanceCount;
    private int _particleFrameCount;
    private readonly float[] _particleUploadScratch = new float[MaxParticleInstances * ParticleFloatsPerInstance];
    private int _gridColorVao;
    private int _gridColorVbo;
    private int _gridColorVertexCount;
    private int _gridColorCapacityBytes;
    private readonly RenderPreparationWorker _renderPreparation;
    private int _gridStaticVertexOffset;
    private int _requestedGridAnchorChunkX = int.MinValue;
    private int _requestedGridAnchorChunkZ = int.MinValue;
    private int _requestedGridDetail = -1;
    private int _requestedGridRegionChunkSpan = -1;
    private bool? _requestedGridShowGrid;
    private double _requestedGridRenderDistance = double.NaN;
    private bool? _requestedGridFloor;
    private bool? _requestedGridVoid;
    private bool _scaledFilterCrisp = true;
    private int _floorVao;
    private int _floorVbo;
    private int _voidVao;
    private int _voidVbo;
    private int _floorVertexCount;
    private int _voidVertexCount;
    private int _atlasTexture;
    private int _atlasLayers;
    private int _blockModelViewProjectionLoc, _blockRegionTranslationLoc, _blockSunLoc, _blockCameraLoc, _blockAtlasLoc, _blockAtmosphereLoc;
    private int _blockAmbientLoc, _blockDirectLoc, _blockSunColorLoc, _blockSimpleDetailLightingLoc;
    private int _opaqueSimpleDetailLightingLoc;
    private int _blockEdgeFadeHorizontalStartLoc;
    private int _blockEdgeFadeHorizontalEndLoc;
    private int _blockEdgeFadeVerticalStartLoc;
    private int _blockEdgeFadeVerticalEndLoc;
    private int _blockLodFadeStartSquaredLoc;
    private int _blockLodFadeEndSquaredLoc;
    private int _blockLodFadeEnabledLoc;
    private int _blockAtmosphereStartSquaredLoc, _blockAtmosphereEndSquaredLoc;
    private bool _atlasNearestFilter = true;
    private int _lineModelLoc, _lineViewLoc, _lineProjectionLoc, _lineColorLoc;
    private int _overlayProgram, _overlayViewLoc, _overlayProjectionLoc;
    private int _overlayDistanceFadeEnabledLoc, _overlayFadeOriginLoc, _overlayFadeStartSquaredLoc, _overlayFadeEndSquaredLoc;
    private int _presentProgram, _presentTextureLoc, _presentVao;
    private int _crosshairVao, _crosshairVbo, _crosshairVertexCount;
    private int _scaledFramebuffer, _scaledColorTexture, _scaledDepthBuffer;
    private int _scaledWidth, _scaledHeight, _scaledSamples;
    private int _multisampleFramebuffer, _multisampleColorBuffer, _multisampleDepthBuffer;
    private int _presentUvScaleLoc, _presentUvMaxLoc;
    private bool _multisampleUnavailable;
    private double _uploadTimeCapMilliseconds = 2.5;
    private long _scaledGpuBytes;
    private bool _scaledFramebufferUnavailable;
    // native OpenTK renderer's presentation target remains stable until the viewport/context is
    // resized. Querying FRAMEBUFFER_BINDING every frame can force a driver round-trip.
    private int _presentationFramebufferId;
    private int _presentationFramebufferCaptured;
    private int _presentationFramebufferRefreshPending = 1;
    private int _lastViewportPixelWidth = -1;
    private int _lastViewportPixelHeight = -1;
    private long _presentationFramebufferQueryCount;
    public long PresentationFramebufferQueryCount => Interlocked.Read(ref _presentationFramebufferQueryCount);

    private int _overlayLineVao, _overlayLineVbo, _previewVao, _previewVbo, _selectionFillVao, _selectionFillVbo;
    private int _overlayLineVertexCount, _previewVertexCount, _selectionFillVertexCount;
    private int _overlayLineCapacityBytes, _previewCapacityBytes, _selectionFillCapacityBytes;
    private float[] _pendingOverlayLines = Array.Empty<float>();
    private float[] _pendingPreviewSurfaces = Array.Empty<float>();
    private float[] _pendingSelectionFill = Array.Empty<float>();
    private bool _overlayLinesPending, _previewSurfacesPending, _selectionFillPending;
    private bool _initialized;
    private int _initializationStage;
    private bool _disposed;
    private bool _graphicsResourcesReleased;
    private int _chunkUploadsPaused;
    private int _lastChunkDrawCalls;
    private int _lastTotalDrawCalls;
    private long _lastRayVoxelInstanceCount;
    private int _lastRayVoxelBatchCount;
    private long _lastRayVoxelProxyVertexCount;
    private long _lastUploadedBytes;
    private int _lastBufferOrphanCount;
    private long _lastBufferOrphanedBytes;
    private double _lastGridBuildMilliseconds;
    private long _gridPreparationRequestCount;
    private long _lastRenderCallbackTimestamp;
    private double _lastGpuSampleMilliseconds;
    private long _lastGpuSampleTimestamp;
    private long _gridBufferUploadCount;
    private const int GpuQueryRingSize = 4;
    private readonly GpuQuerySlot[] _gpuQuerySlots =
    {
        new(), new(), new(), new()
    };
    private bool _gpuTimerQueriesSupported;
    private bool _gpuTimerQueriesInitializationAttempted;
    public RenderFrameMetrics LastFrameMetrics { get; private set; }

    public string ApiName => "OpenGL";
    public string GpuVendor { get; private set; } = "Unknown";
    public string GpuRenderer { get; private set; } = "Unknown";
    public string GraphicsApiVersion { get; private set; } = "Unknown";
    public string GraphicsCapabilitiesSummary { get; private set; } = "OpenGL capabilities have not been queried yet.";
    public int MaximumTextureSize { get; private set; }
    public int MaximumSamples { get; private set; }
    public int MaximumRenderbufferSize { get; private set; }
    public int MaximumVertexAttributes { get; private set; }
    public int OpenGlMajorVersion { get; private set; }
    public int OpenGlMinorVersion { get; private set; }
    public int ActiveSamples { get; private set; }
    public string ShadingLanguageVersion { get; private set; } = "Unknown";
    public bool IsCoreProfile { get; private set; }
    public bool SupportsRequiredOpenGl => OpenGlMajorVersion > 3 || (OpenGlMajorVersion == 3 && OpenGlMinorVersion >= 3);
    public bool IsSoftwareRenderer { get; private set; }
    public bool GpuTimerQueriesSupported => _gpuTimerQueriesSupported;
    public bool GpuTimerQueriesInitialized => _gpuTimerQueriesInitializationAttempted;
    public bool IsInitializationPending => !_initialized;
    public long GridPreparationRequestCount => Interlocked.Read(ref _gridPreparationRequestCount);
    public long GridBufferUploadCount => Interlocked.Read(ref _gridBufferUploadCount);
    public int ResidentChunkMeshCount => Volatile.Read(ref _residentChunkMeshCount);
    public long ResidentChunkVertexCount => Interlocked.Read(ref _residentChunkVertexCount);
    public long ResidentChunkIndexCount => Interlocked.Read(ref _residentChunkIndexCount);
    public long ResidentChunkVertexBufferBytes => Interlocked.Read(ref _residentChunkVertexBufferBytes);
    public long ResidentChunkIndexBufferBytes => Interlocked.Read(ref _residentChunkIndexBufferBytes);
    public long SharedChunkVertexBufferCapacityBytes => Volatile.Read(ref _chunkVertexBufferCapacityBytes);
    public long SharedChunkIndexBufferCapacityBytes => Volatile.Read(ref _chunkIndexBufferCapacityBytes);
    public int LastChunkCandidateCount => Volatile.Read(ref _lastChunkCandidateCount);
    public int LastChunkResidentTestCount => Volatile.Read(ref _lastChunkResidentTestCount);
    public int LastChunkDrawSubmissionCount => Volatile.Read(ref _lastChunkDrawSubmissionCount);
    public long LastRayVoxelInstanceCount => Interlocked.Read(ref _lastRayVoxelInstanceCount);
    public int LastRayVoxelBatchCount => Volatile.Read(ref _lastRayVoxelBatchCount);
    public long LastRayVoxelProxyVertexCount => Interlocked.Read(ref _lastRayVoxelProxyVertexCount);

    public int PendingChunkUploadCount
    {
        get
        {
            if (Volatile.Read(ref _pendingGpuWork) == 0) return 0;
            lock (_commandSync) return _pendingChunkUploads.Count + _pendingRayVoxelUploads.Count;
        }
    }

    public long PendingChunkUploadBytes
    {
        get
        {
            if (Volatile.Read(ref _pendingGpuWork) == 0) return 0;
            lock (_commandSync)
            {
                long total = 0;
                foreach (IndexedChunkMesh mesh in _pendingChunkUploads.Values)
                    total = checked(total + mesh.UploadBytes);
                return checked(total + _pendingRayVoxelUploads.GetTotalBytes(static data => data.UploadBytes));
            }
        }
    }

    private byte[]? _pendingAtlasPixels;
    private int _pendingAtlasLayerCount;
    private bool _atlasUploadPending;


}
