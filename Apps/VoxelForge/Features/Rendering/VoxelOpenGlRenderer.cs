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
    bool CollectGpuDiagnostics);

/// <summary>
/// Hardware accelerated OpenGL 3.3 renderer hosted by OpenTK.GLWpfControl.
/// Chunk meshes are built on worker threads and uploaded only from the GL render callback.
/// </summary>
internal sealed partial class VoxelOpenGlRenderer : IVoxelRenderBackend
{
    private const int BytesPerVertex = PackedVoxelVertexBuilder.Stride;
    private const int ChunkRegionSize = 32;
    private const int TextureSize = 16;
    private const int WorldHeight = 300;
    private const float ChunkEdgeFadeWidth = 16f;
    private const int MaxChunkUploadsPerFrame = 3;
    private const long MaxChunkUploadBytesPerFrame = 3L * 1024L * 1024L;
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
    private readonly HashSet<(int X, int Y, int Z)> _pendingChunkRemovals = new();
    // Reused by the GL render callback so idle frames do not allocate empty queue snapshots.
    private readonly KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh>[] _pendingUploadScratch =
        new KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh>[MaxChunkUploadsPerFrame];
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
    private int _scaledFramebuffer, _scaledColorTexture, _scaledDepthBuffer;
    private int _scaledWidth, _scaledHeight;
    private long _scaledGpuBytes;
    private bool _scaledFramebufferUnavailable;
    // GLWpfControl's presentation target remains stable until the viewport/context is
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
    private long _lastCustomInstanceCount;
    private int _lastCustomInstanceBatchCount;
    private long _lastCustomInstanceIndexReferences;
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
    // Occlusion queries are deliberately delayed and tightly budgeted. A missing,
    // stale, or late result always falls back to drawing the region.
    private const int OcclusionQueryRingSize = 8;
    private const int MaxOcclusionQueriesPerFrame = 4;
    private readonly OcclusionQuerySlot[] _occlusionQuerySlots =
    {
        new(), new(), new(), new(), new(), new(), new(), new()
    };
    private readonly HashSet<GraphicsRegionKey> _occludedRegions = new();
    private int _occlusionBoxVao, _occlusionBoxVbo;
    private bool _occlusionQueriesSupported;
    private long _occlusionEpoch;
    private long _occlusionViewStableSinceTimestamp;
    private int _occlusionQueryCursor;
    private int _occlusionRenderWidth, _occlusionRenderHeight;
    private bool _occlusionCameraInitialized;
    private Vector3 _occlusionCameraPosition, _occlusionCameraForward, _occlusionCameraUp;
    private bool _occlusionCameraOrthographic;
    private float _occlusionCameraFov, _occlusionCameraWidth, _occlusionCameraNear, _occlusionCameraFar, _occlusionAspect;
    private double _occlusionRenderDistance, _occlusionVerticalDistance;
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
    public long LastCustomInstanceCount => Interlocked.Read(ref _lastCustomInstanceCount);
    public int LastCustomInstanceBatchCount => Volatile.Read(ref _lastCustomInstanceBatchCount);
    public long LastCustomInstanceIndexReferences => Interlocked.Read(ref _lastCustomInstanceIndexReferences);

    public int PendingChunkUploadCount
    {
        get
        {
            if (Volatile.Read(ref _pendingGpuWork) == 0) return 0;
            lock (_commandSync) return _pendingChunkUploads.Count;
        }
    }

    private byte[]? _pendingAtlasPixels;
    private int _pendingAtlasLayerCount;
    private bool _atlasUploadPending;

    public void SetChunkMesh(int chunkX, int chunkY, int chunkZ, IndexedChunkMesh mesh)
    {
        if (_disposed) return;
        var key = (chunkX, chunkY, chunkZ);
        lock (_commandSync)
        {
            _pendingChunkRemovals.Remove(key);
            _pendingChunkUploads[key] = mesh ?? IndexedChunkMesh.Empty;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
    }

    // Calls from the application publish immutable latest-value state. The GLWpfControl
    // callback drains commands while its context is current; no WPF objects cross into the backend.
    public void SetOverlayLines(float[] vertices)
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            _pendingOverlayLines = vertices ?? Array.Empty<float>();
            _overlayLinesPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
    }

    public void SetPreviewSurfaces(float[] vertices)
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            _pendingPreviewSurfaces = vertices ?? Array.Empty<float>();
            _previewSurfacesPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
    }

    public void SetSelectionFill(float[] vertices)
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            _pendingSelectionFill = vertices ?? Array.Empty<float>();
            _selectionFillPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
    }

    public void CancelPendingChunkUpload(int chunkX, int chunkY, int chunkZ)
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            _pendingChunkUploads.Remove((chunkX, chunkY, chunkZ));
            Volatile.Write(ref _pendingGpuWork, HasPendingGpuCommands_NoLock() ? 1 : 0);
        }
    }

    public void RemoveChunk(int chunkX, int chunkY, int chunkZ)
    {
        if (_disposed) return;
        var key = (chunkX, chunkY, chunkZ);
        lock (_commandSync)
        {
            _pendingChunkUploads.Remove(key);
            _pendingChunkRemovals.Add(key);
            Volatile.Write(ref _pendingGpuWork, 1);
        }
    }

    public void ClearChunks()
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            _pendingChunkUploads.Clear();
            _pendingChunkRemovals.Clear();
            _clearChunksPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
    }

    public void SetTextureAtlas(IReadOnlyList<byte[]> layers)
    {
        int count = Math.Max(1, layers.Count);
        var combined = new byte[TextureSize * TextureSize * 4 * count];
        if (layers.Count == 0)
        {
            for (int i = 0; i < TextureSize * TextureSize; i++)
            {
                int p = i * 4;
                combined[p] = 255; combined[p + 1] = 255; combined[p + 2] = 255; combined[p + 3] = 255;
            }
        }
        else
        {
            int bytesPerLayer = TextureSize * TextureSize * 4;
            for (int i = 0; i < layers.Count; i++)
            {
                byte[] layer = layers[i] ?? throw new ArgumentException($"Texture layer {i} is null.", nameof(layers));
                if (layer.Length != bytesPerLayer)
                    throw new ArgumentException(
                        $"Texture layer {i} must contain exactly {TextureSize}x{TextureSize} BGRA pixels ({bytesPerLayer} bytes); received {layer.Length}.",
                        nameof(layers));
                System.Buffer.BlockCopy(layer, 0, combined, i * bytesPerLayer, bytesPerLayer);
            }
        }
        lock (_commandSync)
        {
            _pendingAtlasPixels = combined;
            _pendingAtlasLayerCount = count;
            _atlasUploadPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
    }

    public void NotifyViewportResized()
    {
        Interlocked.Exchange(ref _presentationFramebufferRefreshPending, 1);
    }

    public void Render(in RenderFrameSnapshot frame)
    {
        if (_disposed || _graphicsResourcesReleased || frame.PixelWidth <= 0 || frame.PixelHeight <= 0) return;
        RenderCameraState camera = frame.Camera;
        int pixelWidth = frame.PixelWidth, pixelHeight = frame.PixelHeight;
        if (pixelWidth != _lastViewportPixelWidth || pixelHeight != _lastViewportPixelHeight)
        {
            _lastViewportPixelWidth = pixelWidth;
            _lastViewportPixelHeight = pixelHeight;
            Interlocked.Exchange(ref _presentationFramebufferRefreshPending, 1);
        }
        double renderDistance = frame.RenderDistance;
        double verticalRenderDistance = frame.VerticalRenderDistance;
        float renderScale = Math.Clamp(frame.RenderScale, 0.5f, MemoryBudget.MaxRenderScale);
        RenderQualitySettings quality = frame.Quality;
        RenderOptimizationSettings optimizations = frame.Optimizations;
        bool collectDiagnostics = frame.CollectDiagnostics;
        bool collectGpuDiagnostics = collectDiagnostics && frame.CollectGpuDiagnostics;
        long frameStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long previousFrameTimestamp = Interlocked.Exchange(ref _lastRenderCallbackTimestamp, frameStart);
        long frameIntervalTicks = previousFrameTimestamp > 0 ? frameStart - previousFrameTimestamp : 0;
        double measuredFrameIntervalMilliseconds = frameIntervalTicks > 0 &&
            frameIntervalTicks <= (long)(1.5 * System.Diagnostics.Stopwatch.Frequency)
            ? frameIntervalTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency
            : 0;
        long allocationStart = collectDiagnostics ? GC.GetAllocatedBytesForCurrentThread() : 0;
        _lastChunkDrawCalls = 0;
        _lastTotalDrawCalls = 0;
        Interlocked.Exchange(ref _lastCustomInstanceCount, 0);
        Volatile.Write(ref _lastCustomInstanceBatchCount, 0);
        Interlocked.Exchange(ref _lastCustomInstanceIndexReferences, 0);
        _lastUploadedBytes = 0;
        _lastBufferOrphanCount = 0;
        _lastBufferOrphanedBytes = 0;
        _lastGridBuildMilliseconds = 0;
        if (!EnsureInitialized()) return;
        double gpuMillisecondsCompleted = 0;
        int gpuSamplesCompleted = 0;
        double uploadCpuMilliseconds = 0;
        double gridUploadCpuMilliseconds = 0;
        double presentCpuMilliseconds = 0;
        if (collectGpuDiagnostics && !_gpuTimerQueriesInitializationAttempted)
            InitializeGpuTimerQueries();
        if (collectGpuDiagnostics && _gpuTimerQueriesSupported)
            PollGpuTimerQueries(out gpuMillisecondsCompleted, out gpuSamplesCompleted);
        if (gpuSamplesCompleted > 0)
        {
            _lastGpuSampleMilliseconds = gpuMillisecondsCompleted / gpuSamplesCompleted;
            _lastGpuSampleTimestamp = frameStart;
        }
        bool processChunkUploads = quality.DrawChunkPass;
        Volatile.Write(ref _chunkUploadsPaused, processChunkUploads ? 0 : 1);
        if (Volatile.Read(ref _pendingGpuWork) != 0)
        {
            bool hasProcessableCommands;
            lock (_commandSync)
                hasProcessableCommands = HasProcessableGpuCommands_NoLock(processChunkUploads);

            if (hasProcessableCommands)
            {
                long uploadStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                ProcessPendingUploads(GetChunkUploadBudget(), GetChunkUploadByteBudget(), processChunkUploads);
                if (collectDiagnostics)
                    uploadCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - uploadStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
        }
        ApplyAtlasTextureFiltering(optimizations.NearestBlockTextures);

        // The common editor frame has no particles. Avoid entering the shared command
        // lock and copying an empty particle array on those frames.
        if (quality.DrawParticlePass && Volatile.Read(ref _particleInstanceCount) > 0)
        {
            lock (_commandSync)
            {
                _particleFrameCount = _particleInstanceCount;
                if (_particleFrameCount > 0)
                    Array.Copy(_particleInstances, _particleFrameSnapshot, _particleFrameCount);
            }
        }
        else
        {
            _particleFrameCount = 0;
        }

        // In editor/orbit mode the grid is anchored to the world focus, not the
        // orbiting camera position. Otherwise every 16-block camera-position
        // boundary can regenerate and re-upload the grid while merely looking around.
        RequestGridPreparation(frame.GridAnchor.X, frame.GridAnchor.Y,
            renderDistance, quality.GridDetail, quality.ShowGrid && quality.DrawGridPass,
            quality.DrawFloorPass, quality.DrawVoidPass, optimizations.CacheGridRegions);
        long gridUploadStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        ProcessPendingGridPreparation();
        if (collectDiagnostics)
            gridUploadCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - gridUploadStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        int renderWidth = Math.Max(1, (int)Math.Round(pixelWidth * renderScale));
        int renderHeight = Math.Max(1, (int)Math.Round(pixelHeight * renderScale));
        int presentationFramebuffer = 0;
        bool renderScaled = renderScale < 0.999f;
        if (renderScaled)
        {
            if (Interlocked.Exchange(ref _presentationFramebufferRefreshPending, 0) != 0 ||
                Volatile.Read(ref _presentationFramebufferCaptured) == 0)
            {
                GL.GetInteger(GetPName.FramebufferBinding, out int currentPresentationFramebuffer);
                Volatile.Write(ref _presentationFramebufferId, currentPresentationFramebuffer);
                Volatile.Write(ref _presentationFramebufferCaptured, 1);
                Interlocked.Increment(ref _presentationFramebufferQueryCount);
            }
            presentationFramebuffer = Volatile.Read(ref _presentationFramebufferId);
            bool framebufferReady = false;
            try
            {
                framebufferReady = EnsureScaledFramebuffer(renderWidth, renderHeight);
            }
            catch
            {
                _scaledFramebufferUnavailable = true;
                try { DeleteScaledFramebufferResources(); } catch { }
            }

            if (framebufferReady)
            {
                // Keep scaled block rendering pixel-crisp. Linear upscaling blurs silhouettes
                // and makes axis-aligned voxel edges look soft and uneven.
                if (!_scaledFilterCrisp)
                {
                    GL.BindTexture(TextureTarget.Texture2D, _scaledColorTexture);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                    GL.BindTexture(TextureTarget.Texture2D, 0);
                    _scaledFilterCrisp = true;
                }
                GL.BindFramebuffer(FramebufferTarget.Framebuffer, _scaledFramebuffer);
            }
            else
            {
                renderScaled = false;
                renderWidth = pixelWidth;
                renderHeight = pixelHeight;
                GL.BindFramebuffer(FramebufferTarget.Framebuffer, presentationFramebuffer);
            }
        }

        GL.Viewport(0, 0, renderWidth, renderHeight);

        // GLWpfControl and other render passes may leave framebuffer state behind.
        // Establish a known state before clearing/drawing the fullscreen background:
        // scissor and color masks also affect glClear, not only subsequent draw calls.
        GL.Disable(EnableCap.ScissorTest);
        GL.Disable(EnableCap.StencilTest);
        GL.Disable(EnableCap.Blend);
        GL.Disable(EnableCap.CullFace);
        GL.ColorMask(true, true, true, true);
        GL.DepthMask(true);

        int activeGpuQuery = collectGpuDiagnostics ? BeginGpuTimerQuery() : -1;
        double skyPassCpuMilliseconds = 0;
        double voidPassCpuMilliseconds = 0;
        double floorPassCpuMilliseconds = 0;
        double gridPassCpuMilliseconds = 0;
        double chunkPassCpuMilliseconds = 0;
        double particlePassCpuMilliseconds = 0;
        double editorOverlayPassCpuMilliseconds = 0;
        try
        {
            long skyPassStart = collectDiagnostics && quality.DrawSkyPass ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            GL.ClearColor(0.42f, 0.68f, 0.91f, 1.0f);
            SkyboxMesh? skybox = quality.DrawSkyPass ? _skyboxMesh : null;
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

            float aspect = renderWidth / (float)renderHeight;
            Matrix4 view = Matrix4.LookAt(camera.Position, camera.Position + camera.Forward, camera.Up);
            // RenderCameraState carries horizontal FOV. OpenTK expects vertical FOV.
            float verticalFov = camera.Orthographic ? 0f :
                2f * MathF.Atan(MathF.Tan(camera.FieldOfViewRadians * 0.5f) / Math.Max(0.01f, aspect));
            Matrix4 projection = camera.Orthographic
                ? Matrix4.CreateOrthographic(camera.OrthographicWidth, camera.OrthographicWidth / Math.Max(0.01f, aspect), camera.NearPlane, camera.FarPlane)
                : Matrix4.CreatePerspectiveFieldOfView(verticalFov, aspect, camera.NearPlane, camera.FarPlane);

            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.Disable(EnableCap.CullFace);

            // Opaque chunks establish depth first. The sky then runs only on
            // uncovered pixels, avoiding cloud shading behind solid terrain.
            if (quality.DrawChunkPass && _chunks.Count > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                // Keep chunk faces two-sided until winding is visually verified
                // across all generated greedy and microvoxel mesh variants.
                GL.Disable(EnableCap.CullFace);
                DrawChunks(camera, view, projection, renderDistance, verticalRenderDistance, aspect,
                    renderWidth, renderHeight, optimizations.MicrovoxelLod);
                if (collectDiagnostics)
                    chunkPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            else
            {
                PublishChunkSubmissionMetrics(_residentChunks.Count, 0, 0);
            }

            if (skybox is not null)
            {
                skybox.Draw(camera, renderWidth, renderHeight, quality.DrawVoidPass);
                _lastTotalDrawCalls++;
            }
            if (skyPassStart != 0)
                skyPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - skyPassStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            // Transparent world backdrops and editor guides are layered after
            // the sky; depth testing still keeps them behind nearer solid blocks.
            if (quality.DrawVoidPass && _voidVertexCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawVoid(view, projection);
                if (collectDiagnostics)
                    voidPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            if (quality.DrawFloorPass && _floorVertexCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawFloor(view, projection);
                if (collectDiagnostics)
                    floorPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            if (quality.DrawGridPass && _gridColorVertexCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawGrid(view, projection, quality.ShowGrid, camera.Position, renderDistance);
                if (collectDiagnostics)
                    gridPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }

            if (quality.DrawParticlePass && _particleFrameCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawParticles(camera, view, projection, renderDistance, verticalRenderDistance);
                if (collectDiagnostics)
                    particlePassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }

            if (quality.DrawEditorOverlays)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                if (_previewVertexCount > 0) DrawPreviewSurfaces(view, projection);
                if (_selectionFillVertexCount > 0) DrawSelectionFill(view, projection);
                if (_overlayLineVertexCount > 0) DrawOverlayLines(view, projection);
                if (collectDiagnostics)
                    editorOverlayPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }

            if (renderScaled)
            {
                long presentStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                PresentScaledFrame(presentationFramebuffer, pixelWidth, pixelHeight);
                if (collectDiagnostics)
                    presentCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - presentStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
        }
        finally
        {
            EndGpuTimerQuery(activeGpuQuery);
        }

        double cpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - frameStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        double renderSubmissionCpuMilliseconds = Math.Max(0,
            cpuMilliseconds - uploadCpuMilliseconds - gridUploadCpuMilliseconds - presentCpuMilliseconds);
        LastFrameMetrics = new RenderFrameMetrics(cpuMilliseconds,
            collectDiagnostics ? Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocationStart) : 0,
            _lastGridBuildMilliseconds, _gridColorVertexCount, _lastChunkDrawCalls, _lastTotalDrawCalls, _lastUploadedBytes,
            renderScaled ? renderScale : 1.0f, gpuMillisecondsCompleted, gpuSamplesCompleted,
            _gpuTimerQueriesSupported, measuredFrameIntervalMilliseconds,
            uploadCpuMilliseconds, gridUploadCpuMilliseconds, presentCpuMilliseconds,
            skyPassCpuMilliseconds, particlePassCpuMilliseconds, editorOverlayPassCpuMilliseconds,
            renderSubmissionCpuMilliseconds, _lastBufferOrphanCount, _lastBufferOrphanedBytes,
            voidPassCpuMilliseconds, floorPassCpuMilliseconds, gridPassCpuMilliseconds, chunkPassCpuMilliseconds);
    }

    private void ApplyAtlasTextureFiltering(bool nearest)
    {
        if (_atlasTexture == 0 || _atlasNearestFilter == nearest) return;
        GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
        // Do not sample generated mip levels: they average the original 16x16
        // pixel art into smaller images. Filtering applies only to the base tile.
        int minFilter = (int)(nearest ? TextureMinFilter.Nearest : TextureMinFilter.Linear);
        int magFilter = (int)(nearest ? TextureMagFilter.Nearest : TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, minFilter);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, magFilter);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
        _atlasNearestFilter = nearest;
    }

    private bool EnsureScaledFramebuffer(int width, int height)
    {
        if (_scaledFramebufferUnavailable) return false;
        if (_scaledFramebuffer != 0 && _scaledWidth == width && _scaledHeight == height)
            return true;

        DeleteScaledFramebufferResources();
        _scaledFramebuffer = GL.GenFramebuffer();
        _scaledColorTexture = GL.GenTexture();
        _scaledDepthBuffer = GL.GenRenderbuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _scaledFramebuffer);

        GL.BindTexture(TextureTarget.Texture2D, _scaledColorTexture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8,
            width, height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        _scaledFilterCrisp = true;
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _scaledColorTexture, 0);

        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _scaledDepthBuffer);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.DepthComponent24, width, height);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            RenderbufferTarget.Renderbuffer, _scaledDepthBuffer);

        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        if (status != FramebufferErrorCode.FramebufferComplete)
        {
            DeleteScaledFramebufferResources();
            _scaledFramebufferUnavailable = true;
            return false;
        }

        _scaledWidth = width;
        _scaledHeight = height;
        _scaledGpuBytes = (long)width * height * 8L;
        MemoryBudget.AddGpu(_scaledGpuBytes);
        return true;
    }

    private void DeleteScaledFramebufferResources()
    {
        if (_scaledFramebuffer != 0) GL.DeleteFramebuffer(_scaledFramebuffer);
        if (_scaledColorTexture != 0) GL.DeleteTexture(_scaledColorTexture);
        if (_scaledDepthBuffer != 0) GL.DeleteRenderbuffer(_scaledDepthBuffer);
        _scaledFramebuffer = 0;
        _scaledColorTexture = 0;
        _scaledDepthBuffer = 0;
        _scaledWidth = 0;
        _scaledHeight = 0;
        MemoryBudget.AddGpu(-_scaledGpuBytes);
        _scaledGpuBytes = 0;
    }

    private void PresentScaledFrame(int destinationFramebuffer, int outputWidth, int outputHeight)
    {
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, destinationFramebuffer);
        GL.Viewport(0, 0, outputWidth, outputHeight);
        GL.Disable(EnableCap.DepthTest);
        GL.Disable(EnableCap.CullFace);
        GL.Disable(EnableCap.Blend);
        GL.DepthMask(false);
        GL.UseProgram(_presentProgram);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _scaledColorTexture);
        GL.Uniform1(_presentTextureLoc, 0);
        GL.BindVertexArray(_presentVao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        GL.DepthMask(true);
        GL.Enable(EnableCap.DepthTest);
    }

    private bool EnsureInitialized()
    {
        if (_initialized) return true;
        switch (_initializationStage)
        {
            case 0:
                InitializeGraphicsCapabilities();
                break;
            case 1:
                _blockProgram = CreateProgram(BlockVertexShader, BlockFragmentShader);
                _blockOpaqueProgram = CreateProgram(BlockVertexShader, BlockOpaqueFragmentShader);
                break;
            case 2:
                _lineProgram = CreateProgram(LineVertexShader, LineFragmentShader);
                break;
            case 3:
                _particleProgram = CreateProgram(ParticleVertexShader, ParticleFragmentShader);
                break;
            case 4:
                _overlayProgram = CreateProgram(OverlayVertexShader, OverlayFragmentShader);
                break;
            case 5:
                _presentProgram = CreateProgram(PresentVertexShader, PresentFragmentShader);
                break;
            case 6:
                var skybox = new SkyboxMesh();
                lock (_skyTimeSync)
                {
                    _skyboxMesh = skybox;
                    if (_pendingSkyTime is double savedTime) skybox.SetTime(savedTime);
                    if (_pendingSkyTimeSpeed is double savedSpeed) skybox.SetTimeSpeed(savedSpeed);
                }
                break;
            case 7:
                InitializeRendererResources();
                _initialized = true;
                break;
            default:
                return _initialized;
        }
        _initializationStage++;
        return _initialized;
    }

    private void InitializeGraphicsCapabilities()
    {
        GpuVendor = GL.GetString(StringName.Vendor) ?? "Unknown";
        GpuRenderer = GL.GetString(StringName.Renderer) ?? "Unknown";
        GraphicsApiVersion = GL.GetString(StringName.Version) ?? "Unknown";
        ShadingLanguageVersion = GL.GetString((StringName)0x8B8C) ?? "Unknown";
        try { GL.GetInteger(GetPName.MaxTextureSize, out int maxTextureSize); MaximumTextureSize = maxTextureSize; } catch { MaximumTextureSize = 0; }
        try { GL.GetInteger(GetPName.MaxSamples, out int maxSamples); MaximumSamples = maxSamples; } catch { MaximumSamples = 0; }
        try { GL.GetInteger((GetPName)0x821B, out int major); OpenGlMajorVersion = major; } catch { OpenGlMajorVersion = 0; }
        try { GL.GetInteger((GetPName)0x821C, out int minor); OpenGlMinorVersion = minor; } catch { OpenGlMinorVersion = 0; }
        try { GL.GetInteger((GetPName)0x84E8, out int maxRenderbuffer); MaximumRenderbufferSize = maxRenderbuffer; } catch { MaximumRenderbufferSize = 0; }
        try { GL.GetInteger((GetPName)0x8869, out int maxAttributes); MaximumVertexAttributes = maxAttributes; } catch { MaximumVertexAttributes = 0; }
        try { GL.GetInteger((GetPName)0x9126, out int profileMask); IsCoreProfile = (profileMask & 1) != 0; } catch { IsCoreProfile = false; }
        try { GL.GetInteger((GetPName)0x80A9, out int samples); ActiveSamples = Math.Max(0, samples); } catch { ActiveSamples = 0; }
        string rendererText = $"{GpuVendor} {GpuRenderer}".ToLowerInvariant();
        IsSoftwareRenderer = new[] { "llvmpipe", "softpipe", "swiftshader", "lavapipe", "gdi generic", "microsoft basic render driver", "microsoft warp", "software rasterizer" }
            .Any(token => rendererText.Contains(token, StringComparison.Ordinal));
        bool minimumVersion = SupportsRequiredOpenGl;
        GraphicsCapabilitiesSummary =
            $"OpenGL {OpenGlMajorVersion}.{OpenGlMinorVersion} {(IsCoreProfile ? "core" : "non-core/unknown profile")} · minimum 3.3: {(minimumVersion ? "supported" : "NOT CONFIRMED")} · driver: {GraphicsApiVersion} · GLSL: {ShadingLanguageVersion} · max texture: {MaximumTextureSize:N0}px · max renderbuffer: {MaximumRenderbufferSize:N0}px · max vertex attributes: {MaximumVertexAttributes} · driver max MSAA: {MaximumSamples} · active context samples: {ActiveSamples} · GPU timer queries: lazy diagnostics-only initialization" + (IsSoftwareRenderer ? " · WARNING: SOFTWARE RENDERER DETECTED." : ".");
    }

    private void InitializeRendererResources()
    {
        _presentTextureLoc = GL.GetUniformLocation(_presentProgram, "uSource");
        _presentVao = GL.GenVertexArray();
        _gridColorVao = GL.GenVertexArray();
        _gridColorVbo = GL.GenBuffer();
        InitializeColorBuffer(_gridColorVao, _gridColorVbo);
        _blockModelViewProjectionLoc = GL.GetUniformLocation(_blockProgram, "uModelViewProjection");
        _opaqueModelViewProjectionLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uModelViewProjection");
        _opaqueRegionTranslationLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uRegionTranslation");
        _opaqueSunLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uSunDirection");
        _opaqueAmbientLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uAmbientIntensity");
        _opaqueDirectLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uDirectIntensity");
        _opaqueSunColorLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uSunColor");
        _opaqueCameraLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uCameraPosition");
        _opaqueAtlasLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uAtlas");
        _opaqueAtmosphereLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uAtmosphereEnabled");
        _opaqueSimpleDetailLightingLoc = GL.GetUniformLocation(_blockOpaqueProgram, "uSimpleDetailLighting");
        _blockRegionTranslationLoc = GL.GetUniformLocation(_blockProgram, "uRegionTranslation");
        _blockSunLoc = GL.GetUniformLocation(_blockProgram, "uSunDirection");
        _blockAmbientLoc = GL.GetUniformLocation(_blockProgram, "uAmbientIntensity");
        _blockDirectLoc = GL.GetUniformLocation(_blockProgram, "uDirectIntensity");
        _blockSunColorLoc = GL.GetUniformLocation(_blockProgram, "uSunColor");
        _blockCameraLoc = GL.GetUniformLocation(_blockProgram, "uCameraPosition");
        _blockAtlasLoc = GL.GetUniformLocation(_blockProgram, "uAtlas");
        _blockAtmosphereLoc = GL.GetUniformLocation(_blockProgram, "uAtmosphereEnabled");
        _blockSimpleDetailLightingLoc = GL.GetUniformLocation(_blockProgram, "uSimpleDetailLighting");
        _blockEdgeFadeHorizontalStartLoc = GL.GetUniformLocation(_blockProgram, "uEdgeFadeHorizontalStart");
        _blockEdgeFadeHorizontalEndLoc = GL.GetUniformLocation(_blockProgram, "uEdgeFadeHorizontalEnd");
        _blockEdgeFadeVerticalStartLoc = GL.GetUniformLocation(_blockProgram, "uEdgeFadeVerticalStart");
        _blockEdgeFadeVerticalEndLoc = GL.GetUniformLocation(_blockProgram, "uEdgeFadeVerticalEnd");
        _blockLodFadeStartSquaredLoc = GL.GetUniformLocation(_blockProgram, "uLodFadeStartSquared");
        _blockLodFadeEndSquaredLoc = GL.GetUniformLocation(_blockProgram, "uLodFadeEndSquared");
        _blockLodFadeEnabledLoc = GL.GetUniformLocation(_blockProgram, "uLodFadeEnabled");
        _blockAtmosphereStartSquaredLoc = GL.GetUniformLocation(_blockProgram, "uAtmosphereStartSquared");
        _blockAtmosphereEndSquaredLoc = GL.GetUniformLocation(_blockProgram, "uAtmosphereEndSquared");
        _lineModelLoc = GL.GetUniformLocation(_lineProgram, "uModel");
        _lineViewLoc = GL.GetUniformLocation(_lineProgram, "uView");
        _lineProjectionLoc = GL.GetUniformLocation(_lineProgram, "uProjection");
        _lineColorLoc = GL.GetUniformLocation(_lineProgram, "uColor");
        _particleViewLoc = GL.GetUniformLocation(_particleProgram, "uView");
        _particleProjectionLoc = GL.GetUniformLocation(_particleProgram, "uProjection");
        _overlayViewLoc = GL.GetUniformLocation(_overlayProgram, "uView");
        _overlayProjectionLoc = GL.GetUniformLocation(_overlayProgram, "uProjection");
        _overlayDistanceFadeEnabledLoc = GL.GetUniformLocation(_overlayProgram, "uDistanceFadeEnabled");
        _overlayFadeOriginLoc = GL.GetUniformLocation(_overlayProgram, "uFadeOrigin");
        _overlayFadeStartSquaredLoc = GL.GetUniformLocation(_overlayProgram, "uFadeStartSquared");
        _overlayFadeEndSquaredLoc = GL.GetUniformLocation(_overlayProgram, "uFadeEndSquared");
        _floorVao = GL.GenVertexArray();
        _floorVbo = GL.GenBuffer();
        _voidVao = GL.GenVertexArray();
        _voidVbo = GL.GenBuffer();
        _particleVao = GL.GenVertexArray();
        _particleCubeVbo = GL.GenBuffer();
        _particleInstanceVbo = GL.GenBuffer();
        InitializeParticleBuffers();
        _overlayLineVao = GL.GenVertexArray();
        _overlayLineVbo = GL.GenBuffer();
        _previewVao = GL.GenVertexArray();
        _previewVbo = GL.GenBuffer();
        _selectionFillVao = GL.GenVertexArray();
        _selectionFillVbo = GL.GenBuffer();
        InitializeColorBuffer(_overlayLineVao, _overlayLineVbo);
        InitializeColorBuffer(_previewVao, _previewVbo);
        InitializeColorBuffer(_selectionFillVao, _selectionFillVbo);
        _atlasTexture = GL.GenTexture();
        GL.ClearColor(0.018f, 0.028f, 0.045f, 1f);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
        GL.Disable(EnableCap.CullFace);
        GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        InitializeRayVoxelShader();
    }

    private void InitializeGpuTimerQueries()
    {
        if (_gpuTimerQueriesInitializationAttempted) return;
        _gpuTimerQueriesInitializationAttempted = true;
        string versionToken = GraphicsApiVersion.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        string[] versionParts = versionToken.Split('.');
        if (versionParts.Length < 2 ||
            !int.TryParse(versionParts[0], out int major) ||
            !int.TryParse(versionParts[1], out int minor) ||
            major < 3 || (major == 3 && minor < 3))
        {
            _gpuTimerQueriesSupported = false;
            return;
        }

        try
        {
            foreach (var slot in _gpuQuerySlots)
            {
                slot.QueryId = GL.GenQuery();
                if (slot.QueryId == 0)
                    throw new InvalidOperationException("OpenGL did not allocate a timer query object.");
            }
            _gpuTimerQueriesSupported = true;
        }
        catch
        {
            foreach (var slot in _gpuQuerySlots)
            {
                if (slot.QueryId == 0) continue;
                try { GL.DeleteQuery(slot.QueryId); } catch { }
                slot.QueryId = 0;
                slot.Pending = false;
            }
            _gpuTimerQueriesSupported = false;
        }
    }

    private void PollGpuTimerQueries(out double completedMilliseconds, out int completedSamples)
    {
        completedMilliseconds = 0;
        completedSamples = 0;
        if (!_gpuTimerQueriesSupported) return;
        try
        {
            foreach (var slot in _gpuQuerySlots)
            {
                if (!slot.Pending || slot.QueryId == 0) continue;
                GL.GetQueryObject(slot.QueryId, GetQueryObjectParam.QueryResultAvailable, out int available);
                if (available == 0) continue;

                GL.GetQueryObject(slot.QueryId, GetQueryObjectParam.QueryResult, out long elapsedNanoseconds);
                slot.Pending = false;
                if (elapsedNanoseconds < 0) continue;
                completedMilliseconds += elapsedNanoseconds / 1_000_000.0;
                completedSamples++;
            }
        }
        catch
        {
            DisableGpuTimerQueries();
        }
    }

    private int BeginGpuTimerQuery()
    {
        if (!_gpuTimerQueriesSupported) return -1;
        for (int i = 0; i < _gpuQuerySlots.Length; i++)
        {
            var slot = _gpuQuerySlots[i];
            if (slot.Pending || slot.QueryId == 0) continue;
            try
            {
                GL.BeginQuery(QueryTarget.TimeElapsed, slot.QueryId);
                return i;
            }
            catch
            {
                DisableGpuTimerQueries();
                return -1;
            }
        }
        return -1;
    }

    private void EndGpuTimerQuery(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= _gpuQuerySlots.Length) return;
        try
        {
            GL.EndQuery(QueryTarget.TimeElapsed);
            _gpuQuerySlots[slotIndex].Pending = true;
        }
        catch
        {
            DisableGpuTimerQueries();
        }
    }

    private void DisableGpuTimerQueries()
    {
        _gpuTimerQueriesSupported = false;
        foreach (var slot in _gpuQuerySlots)
            slot.Pending = false;
    }

    private sealed class GpuQuerySlot
    {
        public int QueryId;
        public bool Pending;
    }

    private sealed class OcclusionQuerySlot
    {
        public int QueryId;
        public bool Pending;
        public GraphicsRegionKey Region;
        public long Epoch;
    }

    private bool HasPendingGpuCommands_NoLock() =>
        _atlasUploadPending || _clearChunksPending || _pendingChunkUploads.Count > 0 ||
        _pendingChunkRemovals.Count > 0 || _overlayLinesPending || _previewSurfacesPending || _selectionFillPending;

    private bool HasProcessableGpuCommands_NoLock(bool includeChunkUploads) =>
        _atlasUploadPending || _clearChunksPending || _pendingChunkRemovals.Count > 0 ||
        (includeChunkUploads && _pendingChunkUploads.Count > 0) ||
        _overlayLinesPending || _previewSurfacesPending || _selectionFillPending;

    private void OrphanAndUploadArrayBuffer(int capacityBytes, int requiredBytes, float[] data)
    {
        if (capacityBytes <= 0 || requiredBytes < 0 || requiredBytes > capacityBytes)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), "Dynamic buffer capacity must cover the upload.");
        if (requiredBytes == 0) return;

        // Replace the backing store before writing. If the GPU is still consuming the
        // previous frame's data, the driver can keep that storage alive instead of
        // forcing BufferSubData to wait for the earlier draw to finish.
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)capacityBytes, IntPtr.Zero, BufferUsageHint.StreamDraw);
        _lastBufferOrphanCount++;
        _lastBufferOrphanedBytes += capacityBytes;
        GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)requiredBytes, data);
    }

    private void AccountChunkMeshRemoval(ChunkGpuMesh mesh)
    {
        Interlocked.Decrement(ref _residentChunkMeshCount);
        Interlocked.Add(ref _residentChunkVertexCount, -mesh.VertexCount);
        Interlocked.Add(ref _residentChunkIndexCount, -mesh.IndexCount);
        Interlocked.Add(ref _residentChunkVertexBufferBytes, -mesh.VertexCapacityBytes);
    }

    private void DeleteChunkGpuMesh(ChunkGpuMesh mesh)
    {
        if (mesh.VertexCapacityBytes > 0)
            if (mesh.VertexCapacityBytes > 0)
            _chunkVertexRanges.Free(mesh.VertexOffsetBytes, mesh.VertexCapacityBytes);
        AccountChunkMeshRemoval(mesh);
    }

    private static int FloorDivTwo(int value) => value >= 0 ? value / 2 : (value - 1) / 2;

    private long GetRequiredSharedBufferGrowthBytes(int requiredBytes)
    {
        if (_chunkVertexRanges.CanAllocate(requiredBytes)) return 0;
        return (long)NextSharedChunkBufferCapacity(checked(_chunkVertexBufferCapacityBytes + requiredBytes)) - _chunkVertexBufferCapacityBytes;
    }

    private bool TryAllocateChunkRange(int requiredBytes, out int offset)
    {
        if (_chunkVertexRanges.TryAllocate(requiredBytes, out offset)) return true;
        int requestedCapacity = NextSharedChunkBufferCapacity(checked(_chunkVertexBufferCapacityBytes + requiredBytes));
        if (requestedCapacity <= _chunkVertexBufferCapacityBytes || !EnsureChunkBufferCapacity(requestedCapacity))
        { offset = -1; return false; }
        _chunkVertexRanges.Grow(requestedCapacity);
        return _chunkVertexRanges.TryAllocate(requiredBytes, out offset);
    }

    private static int NextSharedChunkBufferCapacity(int requiredBytes)
    {
        int capacity = 8 * 1024 * 1024;
        while (capacity < requiredBytes && capacity <= int.MaxValue / 2) capacity = checked(capacity * 2);
        return Math.Max(requiredBytes, capacity);
    }

    private bool EnsureChunkBufferCapacity(int requestedCapacity)
    {
        if (requestedCapacity <= _chunkVertexBufferCapacityBytes) return true;
        int nextCapacity = NextBufferCapacity(requestedCapacity);
        long additionalBytes = (long)nextCapacity - _chunkVertexBufferCapacityBytes;
        if (MemoryBudget.GpuBytes + additionalBytes > MemoryBudget.GpuLimitBytes) return false;
        if (_chunkVao == 0) _chunkVao = GL.GenVertexArray();
        int previousBuffer = _chunkVbo, replacementBuffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, replacementBuffer);
        GL.BufferData(BufferTarget.CopyWriteBuffer, (IntPtr)nextCapacity, IntPtr.Zero, BufferUsageHint.DynamicDraw);
        if (previousBuffer != 0)
        {
            GL.BindBuffer(BufferTarget.CopyReadBuffer, previousBuffer);
            bool hasRange = false;
            int rangeStart = 0, rangeEnd = 0;
            foreach (KeyValuePair<int, int> range in _chunkVertexRanges.AllocatedRanges)
            {
                int end = checked(range.Key + range.Value);
                if (!hasRange) { rangeStart = range.Key; rangeEnd = end; hasRange = true; }
                else if (range.Key <= rangeEnd) rangeEnd = Math.Max(rangeEnd, end);
                else
                {
                    GL.CopyBufferSubData(BufferTarget.CopyReadBuffer, BufferTarget.CopyWriteBuffer,
                        (IntPtr)rangeStart, (IntPtr)rangeStart, (IntPtr)(rangeEnd - rangeStart));
                    rangeStart = range.Key; rangeEnd = end;
                }
            }
            if (hasRange)
                GL.CopyBufferSubData(BufferTarget.CopyReadBuffer, BufferTarget.CopyWriteBuffer,
                    (IntPtr)rangeStart, (IntPtr)rangeStart, (IntPtr)(rangeEnd - rangeStart));
        }
        GL.BindVertexArray(_chunkVao);
        _chunkVbo = replacementBuffer;
        _chunkVertexBufferCapacityBytes = nextCapacity;
        GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
        ConfigurePackedChunkVertexAttributes();
        GL.BindVertexArray(0);
        if (previousBuffer != 0) GL.DeleteBuffer(previousBuffer);
        GL.BindBuffer(BufferTarget.CopyReadBuffer, 0);
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
        MemoryBudget.AddGpu(additionalBytes);
        return true;
    }

    private bool EnsureSharedQuadIndexBuffer()
    {
        if (_chunkEbo != 0) return true;
        int indexCount = checked(IndexedChunkMeshBuilder.MaxQuadsPerChunk * 6);
        int bytes = checked(indexCount * sizeof(uint));
        if (MemoryBudget.GpuBytes + bytes > MemoryBudget.GpuLimitBytes) return false;
        var indices = new uint[indexCount];
        for (int i = 0; i < indexCount; i++) indices[i] = IndexedChunkMeshBuilder.GetSharedQuadIndex(i);
        if (_chunkVao == 0) _chunkVao = GL.GenVertexArray();
        _chunkEbo = GL.GenBuffer();
        GL.BindVertexArray(_chunkVao);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _chunkEbo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)bytes, indices, BufferUsageHint.StaticDraw);
        GL.BindVertexArray(0);
        _chunkIndexBufferCapacityBytes = bytes;
        Interlocked.Exchange(ref _residentChunkIndexBufferBytes, bytes);
        MemoryBudget.AddGpu(bytes);
        return true;
    }

    private void ConfigurePackedChunkVertexAttributes()
    {
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.UnsignedShort, true, BytesPerVertex, IntPtr.Zero);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 1, VertexAttribPointerType.UnsignedByte, false, BytesPerVertex, (IntPtr)6);
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 2, VertexAttribPointerType.UnsignedShort, true, BytesPerVertex, (IntPtr)8);
        GL.EnableVertexAttribArray(3);
        GL.VertexAttribPointer(3, 1, VertexAttribPointerType.UnsignedShort, false, BytesPerVertex, (IntPtr)12);
        GL.EnableVertexAttribArray(4);
        GL.VertexAttribPointer(4, 1, VertexAttribPointerType.UnsignedByte, true, BytesPerVertex, (IntPtr)14);
        GL.EnableVertexAttribArray(5);
        GL.VertexAttribPointer(5, 1, VertexAttribPointerType.UnsignedByte, true, BytesPerVertex, (IntPtr)15);
        GL.EnableVertexAttribArray(6);
        GL.VertexAttribPointer(6, 1, VertexAttribPointerType.UnsignedByte, true, BytesPerVertex, (IntPtr)7);
    }

    private unsafe void UploadPackedChunkVertices(int byteOffset, PackedVoxelVertex[] vertices)
    {
        fixed (PackedVoxelVertex* data = vertices)
            GL.BufferSubData(BufferTarget.ArrayBuffer, (IntPtr)byteOffset,
                (IntPtr)(vertices.Length * BytesPerVertex), (IntPtr)data);
    }

    private void RequeueChunkUpload((int X, int Y, int Z) key, IndexedChunkMesh mesh)
    {
        lock (_commandSync)
        {
            if (!_clearChunksPending && !_pendingChunkRemovals.Contains(key) && !_pendingChunkUploads.ContainsKey(key))
                _pendingChunkUploads[key] = mesh;
            Volatile.Write(ref _pendingGpuWork, HasPendingGpuCommands_NoLock() ? 1 : 0);
        }
    }

    private int GetChunkUploadBudget()
    {
        RenderFrameMetrics previous = LastFrameMetrics;
        if (IsSoftwareRenderer || previous.CpuMilliseconds <= 0 ||
            previous.FrameCallbackIntervalMilliseconds > 20.5)
            return 1;

        if (!HasRecentGpuSample()) return 1;

        double gpuMs = _lastGpuSampleMilliseconds;
        if (previous.CpuMilliseconds < 4.0 && gpuMs < 5.0) return 2;
        if (previous.CpuMilliseconds < 7.0 && gpuMs < 9.0) return 2;
        return 1;
    }

    private long GetChunkUploadByteBudget()
    {
        RenderFrameMetrics previous = LastFrameMetrics;
        if (IsSoftwareRenderer || previous.CpuMilliseconds <= 0 ||
            previous.FrameCallbackIntervalMilliseconds > 20.5)
            return 512L * 1024L;

        if (!HasRecentGpuSample())
            return 512L * 1024L;

        // Keep uploads small while either side of the render pipeline is busy.
        if (previous.CpuMilliseconds >= 7.0 || _lastGpuSampleMilliseconds >= 9.0)
            return 1L * 1024L * 1024L;
        if (previous.CpuMilliseconds >= 4.0 || _lastGpuSampleMilliseconds >= 5.0)
            return 1L * 1024L * 1024L;
        return MaxChunkUploadBytesPerFrame;
    }

    private bool HasRecentGpuSample() =>
        _gpuTimerQueriesSupported && _lastGpuSampleTimestamp != 0 &&
        System.Diagnostics.Stopwatch.GetTimestamp() - _lastGpuSampleTimestamp <= System.Diagnostics.Stopwatch.Frequency;

    private void OrphanAndUploadElementBuffer(int capacityBytes, int requiredBytes, uint[] data)
    {
        if (capacityBytes <= 0 || requiredBytes < 0 || requiredBytes > capacityBytes)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), "Element buffer capacity must cover the upload.");
        if (requiredBytes == 0) return;
        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)capacityBytes, IntPtr.Zero, BufferUsageHint.StreamDraw);
        _lastBufferOrphanCount++;
        _lastBufferOrphanedBytes += capacityBytes;
        GL.BufferSubData(BufferTarget.ElementArrayBuffer, IntPtr.Zero, (IntPtr)requiredBytes, data);
    }

    private void ProcessPendingUploads(int chunkUploadBudget, long chunkUploadByteBudget, bool processChunkUploads)
    {
        byte[]? atlasPixels;
        int atlasLayerCount;
        bool clearChunks;
        int removalCount;
        int uploadCount = 0;
        float[] overlayLines, previewSurfaces, selectionFill;
        bool overlayPending, previewPending, selectionPending;

        lock (_commandSync)
        {
            atlasPixels = _atlasUploadPending ? _pendingAtlasPixels : null;
            atlasLayerCount = _pendingAtlasLayerCount;
            _pendingAtlasPixels = null;
            _atlasUploadPending = false;

            clearChunks = _clearChunksPending;
            _clearChunksPending = false;

            removalCount = _pendingChunkRemovals.Count;
            if (removalCount > _pendingRemovalScratch.Length)
            {
                int capacity = Math.Max(8, _pendingRemovalScratch.Length);
                while (capacity < removalCount) capacity = checked(capacity * 2);
                Array.Resize(ref _pendingRemovalScratch, capacity);
            }
            if (removalCount > 0)
            {
                _pendingChunkRemovals.CopyTo(_pendingRemovalScratch);
                _pendingChunkRemovals.Clear();
            }

            // A disabled chunk render pass also suspends mesh uploads. Pending
            // results stay queued until the user re-enables chunk rendering.
            if (processChunkUploads)
            {
                long selectedUploadBytes = 0;
                KeyValuePair<(int X, int Y, int Z), IndexedChunkMesh> oversizedUpload = default;
                bool hasOversizedUpload = false;
                int uploadLimit = Math.Clamp(chunkUploadBudget, 1, MaxChunkUploadsPerFrame);
                foreach (var upload in _pendingChunkUploads)
                {
                    if (uploadCount >= uploadLimit) break;
                    long uploadBytes = upload.Value.UploadBytes;
                    if (uploadBytes > chunkUploadByteBudget - selectedUploadBytes)
                    {
                        // Do not let one large mesh block smaller uploads behind it.
                        // If it is the only work available, the fallback below still
                        // allows it to progress instead of remaining queued forever.
                        if (!hasOversizedUpload)
                        {
                            oversizedUpload = upload;
                            hasOversizedUpload = true;
                        }
                        continue;
                    }
                    _pendingUploadScratch[uploadCount++] = upload;
                    selectedUploadBytes += uploadBytes;
                }
                if (uploadCount == 0 && hasOversizedUpload)
                    _pendingUploadScratch[uploadCount++] = oversizedUpload;
                for (int i = 0; i < uploadCount; i++)
                    _pendingChunkUploads.Remove(_pendingUploadScratch[i].Key);
            }

            overlayPending = _overlayLinesPending;
            overlayLines = _pendingOverlayLines;
            _pendingOverlayLines = Array.Empty<float>();
            _overlayLinesPending = false;
            previewPending = _previewSurfacesPending;
            previewSurfaces = _pendingPreviewSurfaces;
            _pendingPreviewSurfaces = Array.Empty<float>();
            _previewSurfacesPending = false;
            selectionPending = _selectionFillPending;
            selectionFill = _pendingSelectionFill;
            _pendingSelectionFill = Array.Empty<float>();
            _selectionFillPending = false;

            // Producers also update this flag while holding _commandSync, so this
            // publication cannot overwrite a concurrently queued command.
            Volatile.Write(ref _pendingGpuWork, HasPendingGpuCommands_NoLock() ? 1 : 0);
        }

        if (atlasPixels is not null)
        {
            GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
            GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8,
                TextureSize, TextureSize, atlasLayerCount, 0,
                PixelFormat.Bgra, PixelType.UnsignedByte, IntPtr.Zero);
            UploadPinned(TextureTarget.Texture2DArray, atlasPixels, (ptr) =>
                GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, 0,
                    TextureSize, TextureSize, atlasLayerCount, PixelFormat.Bgra, PixelType.UnsignedByte, ptr));
            // These are pixel-art tiles, not photographic textures. Keep only the
            // original 16x16 level: mipmaps average pixels into smaller images and
            // visibly change the source artwork at ordinary viewing distances.
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMaxLevel, 0);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            _atlasNearestFilter = true;
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            _atlasLayers = atlasLayerCount;
            _lastUploadedBytes += atlasPixels.Length;
        }

        if (clearChunks)
        {
            ClearChunkInstances();
            ClearChunkRayVoxelData();
            foreach (var old in _chunks.Values)
                DeleteChunkGpuMesh(old);
            _chunks.Clear();
            _residentChunks.Clear();
            _residentRegions.Clear();
        }
        else if (removalCount > 0)
        {
            for (int removalIndex = 0; removalIndex < removalCount; removalIndex++)
            {
                var key = _pendingRemovalScratch[removalIndex];
                RemoveChunkInstances(key);
                RemoveChunkRayVoxelData(key);
                if (_chunks.Remove(key, out var old))
                    DeleteChunkGpuMesh(old);
            }
            // Compact the resident list once for the entire removal batch instead
            // of shifting it once per removed chunk.
            RebuildResidentEntriesFromChunks();
        }

        for (int uploadIndex = 0; uploadIndex < uploadCount; uploadIndex++)
        {
            var pair = _pendingUploadScratch[uploadIndex];
            _pendingUploadScratch[uploadIndex] = default;
            if (pair.Value.IsEmpty)
            {
                RemoveChunkInstances(pair.Key);
                RemoveChunkRayVoxelData(pair.Key);
                if (_chunks.Remove(pair.Key, out var emptyOld))
                {
                    RemoveResidentChunkEntry(pair.Key);
                    DeleteChunkGpuMesh(emptyOld);
                }
                continue;
            }

            IndexedChunkMesh indexedMesh = pair.Value;
            bool hasPrevious = _chunks.TryGetValue(pair.Key, out var previous);
            bool rayOnly = indexedMesh.VertexCount == 0 &&
                indexedMesh.QuadCount == 0 && indexedMesh.HasRayVoxelData &&
                indexedMesh.Instances.Length == 0;

            if (rayOnly)
            {
                // Ray chunks need no packed vertex range or shared quad index buffer.
                // Keep only the chunk's ordering metadata and upload the compact
                // occupancy textures plus instance stream.
                bool rayDataAccepted = SetChunkRayVoxelData(pair.Key, indexedMesh.RayVoxelData);
                if (!rayDataAccepted)
                {
                    MemoryBudget.NoteGpuRefusal();
                    if (hasPrevious && previous!.VertexCapacityBytes == 0)
                        continue;
                    // Preserve legacy geometry if this update was supplied with it.
                    // Normal world chunks are ray-only and will retry after the budget
                    // guard has recovered rather than allocating duplicate meshes.
                    continue;
                }

                var rayMesh = new ChunkGpuMesh(-1, 0, 0, 0, 0);
                UpsertResidentChunkEntry(pair.Key, rayMesh);
                _chunks[pair.Key] = rayMesh;
                SetChunkInstances(pair.Key, indexedMesh.Instances);

                if (!hasPrevious)
                    Interlocked.Increment(ref _residentChunkMeshCount);
                Interlocked.Add(ref _residentChunkVertexCount, -(hasPrevious ? previous!.VertexCount : 0));
                Interlocked.Add(ref _residentChunkIndexCount, -(hasPrevious ? previous!.IndexCount : 0));
                Interlocked.Add(ref _residentChunkVertexBufferBytes, -(hasPrevious ? previous!.VertexCapacityBytes : 0));

                if (hasPrevious && previous!.VertexCapacityBytes > 0)
                    _chunkVertexRanges.Free(previous.VertexOffsetBytes, previous.VertexCapacityBytes);
                continue;
            }

            int requiredVertexBytes = checked(indexedMesh.VertexCount * BytesPerVertex);
            int vertexCapacityBytes = NextChunkBufferCapacity(requiredVertexBytes);
            bool reusePreviousRanges = hasPrevious && previous!.VertexCapacityBytes >= vertexCapacityBytes;
            bool resizedPreviousRange = false;
            if (!EnsureSharedQuadIndexBuffer())
            {
                RequeueChunkUpload(pair.Key, indexedMesh);
                MemoryBudget.NoteGpuRefusal();
                continue;
            }
            if (hasPrevious && previous!.VertexCapacityBytes > 0 && !reusePreviousRanges)
                resizedPreviousRange = _chunkVertexRanges.TryResizeInPlace(
                    previous.VertexOffsetBytes, previous.VertexCapacityBytes, vertexCapacityBytes);
            bool retainPreviousRange = reusePreviousRanges || resizedPreviousRange;
            long bufferGrowthBytes = retainPreviousRange ? 0 : GetRequiredSharedBufferGrowthBytes(vertexCapacityBytes);
            if (bufferGrowthBytes > 0 && MemoryBudget.GpuBytes + bufferGrowthBytes > MemoryBudget.GpuLimitBytes)
            {
                RequeueChunkUpload(pair.Key, indexedMesh);
                MemoryBudget.NoteGpuRefusal();
                continue;
            }
            int vertexOffsetBytes = retainPreviousRange ? previous!.VertexOffsetBytes : -1;
            int committedVertexCapacityBytes = reusePreviousRanges ? previous!.VertexCapacityBytes : vertexCapacityBytes;
            bool allocatedVertexRange = false;
            bool meshCommitted = false;

            if (!retainPreviousRange)
            {
                if (!TryAllocateChunkRange(vertexCapacityBytes, out vertexOffsetBytes))
                {
                    RequeueChunkUpload(pair.Key, indexedMesh);
                    MemoryBudget.NoteGpuRefusal();
                    continue;
                }
                allocatedVertexRange = true;
            }

            try
            {
                GL.BindVertexArray(_chunkVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
                UploadPackedChunkVertices(vertexOffsetBytes, indexedMesh.Vertices);
                GL.BindVertexArray(0);
                _lastUploadedBytes += requiredVertexBytes;
                bool rayDataAccepted = SetChunkRayVoxelData(pair.Key, indexedMesh.RayVoxelData);
                if (!rayDataAccepted && indexedMesh.VertexCount == 0)
                {
                    if (allocatedVertexRange) _chunkVertexRanges.Free(vertexOffsetBytes, vertexCapacityBytes);
                    RequeueChunkUpload(pair.Key, indexedMesh);
                    MemoryBudget.NoteGpuRefusal();
                    continue;
                }

                var uploadedMesh = new ChunkGpuMesh(vertexOffsetBytes,
                    indexedMesh.VertexCount, indexedMesh.IndexCount, indexedMesh.BaseIndexCount,
                    committedVertexCapacityBytes);
                UpsertResidentChunkEntry(pair.Key, uploadedMesh);
                _chunks[pair.Key] = uploadedMesh;
                meshCommitted = true;
                SetChunkInstances(pair.Key, indexedMesh.Instances);

                if (!hasPrevious)
                    Interlocked.Increment(ref _residentChunkMeshCount);
                Interlocked.Add(ref _residentChunkVertexCount, indexedMesh.VertexCount - (hasPrevious ? previous!.VertexCount : 0));
                Interlocked.Add(ref _residentChunkIndexCount, indexedMesh.IndexCount - (hasPrevious ? previous!.IndexCount : 0));
                Interlocked.Add(ref _residentChunkVertexBufferBytes,
                    committedVertexCapacityBytes - (hasPrevious ? previous!.VertexCapacityBytes : 0));

                if (hasPrevious && !retainPreviousRange && previous!.VertexCapacityBytes > 0)
                    _chunkVertexRanges.Free(previous.VertexOffsetBytes, previous.VertexCapacityBytes);
            }
            catch
            {
                GL.BindVertexArray(0);
                RebuildResidentEntriesFromChunks();
                if (!meshCommitted)
                {
                    if (allocatedVertexRange) _chunkVertexRanges.Free(vertexOffsetBytes, vertexCapacityBytes);
                    if (resizedPreviousRange)
                        _chunkVertexRanges.TryResizeInPlace(vertexOffsetBytes, vertexCapacityBytes, previous!.VertexCapacityBytes);
                }
                throw;
            }
        }

        if (overlayPending)
        {
            _overlayLineVertexCount = UploadColorBuffer(_overlayLineVao, _overlayLineVbo, overlayLines, ref _overlayLineCapacityBytes);
            _lastUploadedBytes += (long)overlayLines.Length * sizeof(float);
        }
        if (previewPending)
        {
            _previewVertexCount = UploadColorBuffer(_previewVao, _previewVbo, previewSurfaces, ref _previewCapacityBytes);
            _lastUploadedBytes += (long)previewSurfaces.Length * sizeof(float);
        }
        if (selectionPending)
        {
            _selectionFillVertexCount = UploadColorBuffer(_selectionFillVao, _selectionFillVbo, selectionFill, ref _selectionFillCapacityBytes);
            _lastUploadedBytes += (long)selectionFill.Length * sizeof(float);
        }

        if (clearChunks || removalCount > 0 || uploadCount > 0)
        {
            // Incremental insert/remove bookkeeping can temporarily shift the first
            // chunk of a region when its former first entry is replaced. Rebuild the
            // compact region ranges once after the whole upload batch from the sorted
            // resident chunk list, so every range is valid before the next draw.
            RebuildResidentRegionEntries();
            InvalidateOcclusionResults();
        }
    }

    private void RebuildResidentEntriesFromChunks()
    {
        _residentChunks.Clear();
        foreach (var pair in _chunks)
        {
            int regionX = FloorDivTwo(pair.Key.X);
            int regionY = FloorDivTwo(pair.Key.Y);
            int regionZ = FloorDivTwo(pair.Key.Z);
            var region = new GraphicsRegionKey(regionX, regionY, regionZ);
            _residentChunks.Add(new RenderChunkEntry(region,
                Matrix4.CreateTranslation(regionX * (float)ChunkRegionSize,
                    regionY * (float)ChunkRegionSize, regionZ * (float)ChunkRegionSize),
                pair.Key.X, pair.Key.Y, pair.Key.Z, pair.Value));
        }
        _residentChunks.Sort(CompareResidentEntries);

        _residentRegions.Clear();
        for (int i = 0; i < _residentChunks.Count; i++)
        {
            RenderChunkEntry chunk = _residentChunks[i];
            if (_residentRegions.Count > 0 &&
                _residentRegions[^1].Region == chunk.Region)
            {
                RenderRegionEntry previous = _residentRegions[^1];
                _residentRegions[^1] = previous with { ChunkCount = previous.ChunkCount + 1 };
            }
            else
            {
                _residentRegions.Add(new RenderRegionEntry(chunk.Region, chunk.RegionModel, i, 1));
            }
        }
    }

    private void RebuildResidentRegionEntries()
    {
        _residentRegions.Clear();
        for (int i = 0; i < _residentChunks.Count; i++)
        {
            RenderChunkEntry chunk = _residentChunks[i];
            if (_residentRegions.Count > 0 && _residentRegions[^1].Region == chunk.Region)
            {
                RenderRegionEntry previous = _residentRegions[^1];
                _residentRegions[^1] = previous with { ChunkCount = previous.ChunkCount + 1 };
            }
            else
            {
                _residentRegions.Add(new RenderRegionEntry(chunk.Region, chunk.RegionModel, i, 1));
            }
        }
    }

    private void UpsertResidentChunkEntry((int X, int Y, int Z) key, ChunkGpuMesh mesh)
    {
        RemoveResidentChunkEntry(key);
        int regionX = FloorDivTwo(key.X);
        int regionY = FloorDivTwo(key.Y);
        int regionZ = FloorDivTwo(key.Z);
        var region = new GraphicsRegionKey(regionX, regionY, regionZ);
        var entry = new RenderChunkEntry(region,
            Matrix4.CreateTranslation(regionX * (float)ChunkRegionSize,
                regionY * (float)ChunkRegionSize, regionZ * (float)ChunkRegionSize),
            key.X, key.Y, key.Z, mesh);

        int low = 0, high = _residentChunks.Count;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (CompareResidentEntries(_residentChunks[middle], entry) < 0) low = middle + 1;
            else high = middle;
        }
        _residentChunks.Insert(low, entry);
        InsertResidentRegionEntry(region, entry.RegionModel, low);
    }

    private void RemoveResidentChunkEntry((int X, int Y, int Z) key)
    {
        var region = new GraphicsRegionKey(FloorDivTwo(key.X), FloorDivTwo(key.Y), FloorDivTwo(key.Z));
        int low = 0, high = _residentChunks.Count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            RenderChunkEntry candidate = _residentChunks[middle];
            int comparison = CompareResidentKey(candidate, region, key.X, key.Y, key.Z);
            if (comparison == 0)
            {
                _residentChunks.RemoveAt(middle);
                RemoveResidentRegionEntry(region);
                return;
            }
            if (comparison < 0) low = middle + 1;
            else high = middle - 1;
        }
    }

    private void InsertResidentRegionEntry(GraphicsRegionKey region, Matrix4 regionModel, int chunkIndex)
    {
        int low = 0, high = _residentRegions.Count;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (CompareRegionKeys(_residentRegions[middle].Region, region) < 0) low = middle + 1;
            else high = middle;
        }

        if (low < _residentRegions.Count && _residentRegions[low].Region == region)
        {
            RenderRegionEntry existing = _residentRegions[low];
            _residentRegions[low] = existing with { ChunkCount = existing.ChunkCount + 1 };
        }
        else
        {
            _residentRegions.Insert(low, new RenderRegionEntry(region, regionModel, chunkIndex, 1));
        }

        for (int i = low + 1; i < _residentRegions.Count; i++)
        {
            RenderRegionEntry following = _residentRegions[i];
            _residentRegions[i] = following with { FirstChunkIndex = following.FirstChunkIndex + 1 };
        }
    }

    private void RemoveResidentRegionEntry(GraphicsRegionKey region)
    {
        int low = 0, high = _residentRegions.Count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            int comparison = CompareRegionKeys(_residentRegions[middle].Region, region);
            if (comparison == 0)
            {
                RenderRegionEntry existing = _residentRegions[middle];
                if (existing.ChunkCount == 1)
                    _residentRegions.RemoveAt(middle);
                else
                    _residentRegions[middle] = existing with { ChunkCount = existing.ChunkCount - 1 };

                for (int i = middle + 1; i < _residentRegions.Count; i++)
                {
                    RenderRegionEntry following = _residentRegions[i];
                    _residentRegions[i] = following with { FirstChunkIndex = following.FirstChunkIndex - 1 };
                }
                return;
            }
            if (comparison < 0) low = middle + 1;
            else high = middle - 1;
        }
    }

    private static int CompareRegionKeys(GraphicsRegionKey left, GraphicsRegionKey right)
    {
        int c = left.X.CompareTo(right.X);
        if (c != 0) return c;
        c = left.Y.CompareTo(right.Y);
        return c != 0 ? c : left.Z.CompareTo(right.Z);
    }

    private static int CompareResidentEntries(RenderChunkEntry left, RenderChunkEntry right)
    {
        int c = left.Region.X.CompareTo(right.Region.X);
        if (c != 0) return c;
        c = left.Region.Y.CompareTo(right.Region.Y);
        if (c != 0) return c;
        c = left.Region.Z.CompareTo(right.Region.Z);
        if (c != 0) return c;
        c = left.ChunkX.CompareTo(right.ChunkX);
        if (c != 0) return c;
        c = left.ChunkY.CompareTo(right.ChunkY);
        return c != 0 ? c : left.ChunkZ.CompareTo(right.ChunkZ);
    }

    private static int CompareResidentKey(RenderChunkEntry entry, GraphicsRegionKey region,
        int chunkX, int chunkY, int chunkZ)
    {
        int c = entry.Region.X.CompareTo(region.X);
        if (c != 0) return c;
        c = entry.Region.Y.CompareTo(region.Y);
        if (c != 0) return c;
        c = entry.Region.Z.CompareTo(region.Z);
        if (c != 0) return c;
        c = entry.ChunkX.CompareTo(chunkX);
        if (c != 0) return c;
        c = entry.ChunkY.CompareTo(chunkY);
        return c != 0 ? c : entry.ChunkZ.CompareTo(chunkZ);
    }

    // Rebuild only the compact region ranges; both lists retain capacity after warm-up.
    private static void InitializeColorBuffer(int vao, int vbo)
    {
        GL.BindVertexArray(vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)0, IntPtr.Zero, BufferUsageHint.DynamicDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 7 * sizeof(float), 0);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 7 * sizeof(float), 3 * sizeof(float));
        GL.BindVertexArray(0);
    }

    private int UploadColorBuffer(int vao, int vbo, float[] vertices, ref int capacityBytes)
    {
        if (vao == 0 || vbo == 0) return 0;
        if (vertices.Length < 7) return 0;

        int requiredBytes = checked(vertices.Length * sizeof(float));
        GL.BindVertexArray(vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
        if (requiredBytes > capacityBytes)
            capacityBytes = NextBufferCapacity(requiredBytes);
        OrphanAndUploadArrayBuffer(capacityBytes, requiredBytes, vertices);
        GL.BindVertexArray(0);
        return vertices.Length / 7;
    }

    private static void UploadPinned(TextureTarget target, byte[] data, Action<IntPtr> upload)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try { upload(handle.AddrOfPinnedObject()); }
        finally { handle.Free(); }
    }

    public void SetParticles(IReadOnlyList<ParticleInstance> particles, int? particleCount = null)
    {
        if (_disposed) return;
        int count = Math.Clamp(particleCount ?? particles.Count, 0, Math.Min(MaxParticleInstances, particles.Count));
        lock (_commandSync)
        {
            for (int i = 0; i < count; i++) _particleInstances[i] = particles[i];
            Volatile.Write(ref _particleInstanceCount, count);
        }
    }

    private void InitializeParticleBuffers()
    {
        float[] cube = CreateParticleCubeVertices();
        GL.BindVertexArray(_particleVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _particleCubeVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(cube.Length * sizeof(float)), cube, BufferUsageHint.StaticDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);

        GL.BindBuffer(BufferTarget.ArrayBuffer, _particleInstanceVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(MaxParticleInstances * ParticleFloatsPerInstance * sizeof(float)), IntPtr.Zero, BufferUsageHint.DynamicDraw);
        int stride = ParticleFloatsPerInstance * sizeof(float);
        GL.EnableVertexAttribArray(1); GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, 0); GL.VertexAttribDivisor(1, 1);
        GL.EnableVertexAttribArray(2); GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float)); GL.VertexAttribDivisor(2, 1);
        GL.EnableVertexAttribArray(3); GL.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, stride, 4 * sizeof(float)); GL.VertexAttribDivisor(3, 1);
        GL.EnableVertexAttribArray(4); GL.VertexAttribPointer(4, 3, VertexAttribPointerType.Float, false, stride, 8 * sizeof(float)); GL.VertexAttribDivisor(4, 1);
        GL.BindVertexArray(0);
    }

    private static float[] CreateParticleCubeVertices()
    {
        var data = new List<float>(36 * 3);
        void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            Vector3[] q = [a, b, c, a, c, d];
            foreach (var p in q) { data.Add(p.X); data.Add(p.Y); data.Add(p.Z); }
        }
        const float h = 0.5f;
        Face(new(-h,h,-h), new(-h,h,h), new(h,h,h), new(h,h,-h));
        Face(new(-h,-h,h), new(-h,-h,-h), new(h,-h,-h), new(h,-h,h));
        Face(new(h,-h,-h), new(h,h,-h), new(h,h,h), new(h,-h,h));
        Face(new(-h,-h,h), new(-h,h,h), new(-h,h,-h), new(-h,-h,-h));
        Face(new(-h,-h,h), new(h,-h,h), new(h,h,h), new(-h,h,h));
        Face(new(h,-h,-h), new(-h,-h,-h), new(-h,h,-h), new(h,h,-h));
        return data.ToArray();
    }

    public event Action? RenderWorkReady;

    private readonly Action _renderPreparationReadyHandler;

    public VoxelOpenGlRenderer(PerformancePhaseCollector phaseTimings)
    {
        _frontToBackRegionComparer = CompareRegionsFrontToBack;
        _renderPreparation = new RenderPreparationWorker(phaseTimings);
        _renderPreparationReadyHandler = () => RenderWorkReady?.Invoke();
        _renderPreparation.WorkCompleted += _renderPreparationReadyHandler;
    }

    public double? GetSkyTime()
    {
        lock (_skyTimeSync) return _skyboxMesh?.GetTime() ?? _pendingSkyTime;
    }

    public double? GetSkyTimeSpeed()
    {
        lock (_skyTimeSync) return _skyboxMesh?.GetTimeSpeed() ?? _pendingSkyTimeSpeed;
    }

    public void SetSkyTime(double normalizedTime)
    {
        if (!double.IsFinite(normalizedTime)) return;
        lock (_skyTimeSync)
        {
            _pendingSkyTime = normalizedTime;
            _skyboxMesh?.SetTime(normalizedTime);
        }
    }

    public void SetSkyTimeSpeed(double multiplier)
    {
        if (!double.IsFinite(multiplier)) return;
        lock (_skyTimeSync)
        {
            _pendingSkyTimeSpeed = multiplier;
            _skyboxMesh?.SetTimeSpeed(multiplier);
        }
    }

    public bool HasPendingUploads
    {
        get
        {
            if (_renderPreparation.HasCompleted)
                return true;
            if (Volatile.Read(ref _pendingGpuWork) == 0)
                return false;

            bool includeChunkUploads = Volatile.Read(ref _chunkUploadsPaused) == 0;
            lock (_commandSync)
                return HasProcessableGpuCommands_NoLock(includeChunkUploads);
        }
    }

    private void DrawVoid(Matrix4 view, Matrix4 projection)
    {
        if (_voidVertexCount <= 0) return;
        // A translucent blue-slate void lets the brighter horizon sky blend through
        // its distant edge instead of ending at a hard black line.
        DrawLinesOrTriangles(_voidVao, PrimitiveType.Triangles, _voidVertexCount, view, projection,
            0.10f, 0.17f, 0.23f, 0.78f, blend: true);
    }

    private void DrawFloor(Matrix4 view, Matrix4 projection)
    {
        if (_floorVertexCount <= 0) return;
        DrawLinesOrTriangles(_floorVao, PrimitiveType.Triangles, _floorVertexCount, view, projection,
            0.88f, 0.91f, 0.94f, 0.74f, blend: true);
    }

    private void DrawGrid(Matrix4 view, Matrix4 projection, bool showGrid, Vector3 cameraPosition, double renderDistance)
    {
        if (_gridColorVertexCount <= 0 || _gridColorVao == 0) return;
        int firstVertex = showGrid ? 0 : _gridStaticVertexOffset;
        int vertexCount = _gridColorVertexCount - firstVertex;
        if (vertexCount <= 0) return;
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        // The grid geometry is already clipped to the player's current chunk.
        // Keep it fully visible there, independent of world render distance.
        GL.Uniform1(_overlayDistanceFadeEnabledLoc, 0);
        GL.BindVertexArray(_gridColorVao);
        GL.DrawArrays(PrimitiveType.Lines, firstVertex, vertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.Uniform1(_overlayDistanceFadeEnabledLoc, 0);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
    }

    private void DrawLinesOrTriangles(int vao, PrimitiveType primitive, int vertexCount,
        Matrix4 view, Matrix4 projection, float r, float g, float b, float a, bool blend)
    {
        if (vertexCount <= 0 || vao == 0) return;
        GL.UseProgram(_lineProgram);
        Matrix4 identity = Matrix4.Identity;
        GL.UniformMatrix4(_lineModelLoc, true, ref identity);
        GL.UniformMatrix4(_lineViewLoc, true, ref view);
        GL.UniformMatrix4(_lineProjectionLoc, true, ref projection);
        GL.Uniform4(_lineColorLoc, r, g, b, a);
        if (blend)
        {
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.DepthMask(false);
        }
        GL.BindVertexArray(vao);
        GL.DrawArrays(primitive, 0, vertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        if (blend)
        {
            GL.DepthMask(true);
            GL.Disable(EnableCap.Blend);
        }
    }

    private int CompareRegionsFrontToBack(RenderRegionEntry left, RenderRegionEntry right)
    {
        Vector3 leftCenter = new(left.Region.X * 32f + 16f, left.Region.Y * 32f + 16f, left.Region.Z * 32f + 16f);
        Vector3 rightCenter = new(right.Region.X * 32f + 16f, right.Region.Y * 32f + 16f, right.Region.Z * 32f + 16f);
        float leftDistance = (leftCenter - _regionSortCameraPosition).LengthSquared;
        float rightDistance = (rightCenter - _regionSortCameraPosition).LengthSquared;
        int distanceOrder = leftDistance.CompareTo(rightDistance);
        return distanceOrder != 0 ? distanceOrder : CompareRegionKeys(left.Region, right.Region);
    }

    // Built once per render frame. All chunk/region tests reuse these camera values,
    // avoiding per-chunk trigonometry and square roots in the hot draw loop.
    private readonly struct RenderFrustum
    {
        private readonly Vector3 _position;
        private readonly Vector3 _forward;
        private readonly Vector3 _right;
        private readonly Vector3 _up;
        private readonly bool _orthographic;
        private readonly float _halfWidth;
        private readonly float _halfHeight;
        private readonly float _horizontalTan;
        private readonly float _verticalTan;
        private readonly float _horizontalPlaneRadiusScale;
        private readonly float _verticalPlaneRadiusScale;
        private readonly float _nearPlane;
        private readonly float _farPlane;
        private readonly float _horizontalRenderLimit;
        private readonly float _verticalRenderLimit;

        public RenderFrustum(RenderCameraState camera, Vector3 forward, Vector3 right, Vector3 up,
            float aspect, double horizontalRenderDistance, double verticalRenderDistance)
        {
            _position = camera.Position;
            _forward = forward;
            _right = right;
            _up = up;
            _orthographic = camera.Orthographic;
            _halfWidth = Math.Max(0.5f, camera.OrthographicWidth * 0.5f);
            _halfHeight = _halfWidth / Math.Max(0.01f, aspect);
            _horizontalTan = camera.Orthographic ? 0f : MathF.Tan(Math.Clamp(
                camera.FieldOfViewRadians, 0.05f, MathF.PI - 0.05f) * 0.5f);
            _verticalTan = _horizontalTan / Math.Max(0.01f, aspect);
            _horizontalPlaneRadiusScale = MathF.Sqrt(1f + _horizontalTan * _horizontalTan);
            _verticalPlaneRadiusScale = MathF.Sqrt(1f + _verticalTan * _verticalTan);
            _nearPlane = camera.NearPlane;
            _farPlane = camera.FarPlane;
            _horizontalRenderLimit = Math.Max((float)horizontalRenderDistance, camera.NearPlane);
            _verticalRenderLimit = (float)verticalRenderDistance;
        }

        public bool IntersectsSphere(Vector3 center, float radius)
        {
            Vector3 delta = center - _position;
            float horizontalLimit = _horizontalRenderLimit + radius;
            float horizontalDistanceSquared = delta.X * delta.X + delta.Z * delta.Z;
            if (horizontalDistanceSquared > horizontalLimit * horizontalLimit ||
                MathF.Abs(delta.Y) > _verticalRenderLimit + radius)
                return false;

            float depth = Vector3.Dot(delta, _forward);
            if (depth + radius < _nearPlane || depth - radius > _farPlane)
                return false;

            float horizontal = MathF.Abs(Vector3.Dot(delta, _right));
            float vertical = MathF.Abs(Vector3.Dot(delta, _up));
            if (_orthographic)
                return horizontal <= _halfWidth + radius &&
                       vertical <= _halfHeight + radius;

            return horizontal - depth * _horizontalTan <= radius * _horizontalPlaneRadiusScale &&
                   vertical - depth * _verticalTan <= radius * _verticalPlaneRadiusScale;
        }
    }

    private void DrawChunks(RenderCameraState camera, Matrix4 view, Matrix4 projection,
        double renderDistance, double verticalRenderDistance, float aspect,
        int renderWidth, int renderHeight, bool microvoxelLodEnabled)
    {
        var residentChunks = _residentChunks;
        int residentChunkCount = residentChunks.Count;
        if (residentChunkCount == 0 || _residentRegions.Count == 0 || _chunkVao == 0)
        {
            PublishChunkSubmissionMetrics(residentChunkCount, 0, 0);
            return;
        }

        // Fade microvoxel detail smoothly in the shader instead of switching it off
        // at a projected-pixel threshold. Base block geometry remains fully intact.
        // Preserve the full chunk detail through nearby and mid-range views.
        // Begin fading only beyond 30 blocks, with a gradual transition out to 90
        // blocks (or the configured render-distance edge for larger worlds).
        const float lodFadeStart = 30.0f;
        float lodFadeEnd = (float)Math.Max(90.0, renderDistance * 0.98);
        float lodFadeStartSquared = lodFadeStart * lodFadeStart;
        float lodFadeEndSquared = lodFadeEnd * lodFadeEnd;
        if (_multiDrawCounts.Length < residentChunkCount)
        {
            _multiDrawCounts = new int[residentChunkCount];
            _multiDrawOffsets = new IntPtr[residentChunkCount];
            _multiDrawBaseVertices = new int[residentChunkCount];
        }

        _regionSortCameraPosition = camera.Position;
        _frontToBackRegions.Clear();
        _frontToBackRegions.AddRange(_residentRegions);
        _frontToBackRegions.Sort(_frontToBackRegionComparer);

        Vector3 forward = camera.Forward.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Forward) : -Vector3.UnitZ;
        Vector3 upHint = camera.Up.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Up) : Vector3.UnitY;
        Vector3 right = Vector3.Cross(forward, upHint);
        if (right.LengthSquared < 1e-8f) right = Vector3.UnitX;
        else right = Vector3.Normalize(right);
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));
        // Depth testing handles proxy visibility in the ray renderer. Avoid
        // per-region occlusion queries and stale query results during camera motion.
        int regionCount = _frontToBackRegions.Count;
        _occludedRegions.Clear();
        // Frustum parameters are calculated once, then reused for every region and chunk.
        RenderFrustum frustum = new(camera, forward, right, up, aspect,
            renderDistance, verticalRenderDistance);

        var skyLighting = _skyboxMesh?.GetLightingState() ??
            (new Vector3(-0.42f, 0.86f, -0.30f), 0.78f, 0.22f, Vector3.One);
        float horizontalFadeEnd = Math.Max(1f, (float)renderDistance);
        float verticalFadeEnd = Math.Max(1f, (float)verticalRenderDistance);
        float horizontalFadeStart = Math.Max(0f, horizontalFadeEnd - ChunkEdgeFadeWidth);
        float verticalFadeStart = Math.Max(0f, verticalFadeEnd - ChunkEdgeFadeWidth);
        Matrix4 viewProjection = view * projection;

        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
        GL.Disable(EnableCap.Blend);
        GL.DepthMask(true);
        GL.BindVertexArray(_chunkVao);

        // Regions fully inside both fade starts use a shader with no discard,
        // preserving early-Z for the majority of opaque terrain.
        SetBlockLightingUniforms(_blockOpaqueProgram, _opaqueSunLoc, _opaqueAmbientLoc,
            _opaqueDirectLoc, _opaqueSunColorLoc, _opaqueCameraLoc, _opaqueAtlasLoc,
            _opaqueAtmosphereLoc, camera, skyLighting);
        int visibleChunkCount = 0;
        int drawSubmissionCount = 0;
        for (int regionIndex = 0; regionIndex < regionCount; regionIndex++)
        {
            RenderRegionEntry regionEntry = _frontToBackRegions[regionIndex];
            if (!IsRegionInFrustum(regionEntry.Region, frustum)) continue;
            if (!IsRegionInsideFadeStart(regionEntry.Region, camera.Position,
                horizontalFadeStart, verticalFadeStart)) continue;
            if (_occludedRegions.Contains(regionEntry.Region)) continue;
            int drawn = DrawChunkRegion(regionEntry, residentChunks, frustum, viewProjection,
                camera.Position, lodFadeEndSquared, false, microvoxelLodEnabled,
                _opaqueModelViewProjectionLoc, _opaqueRegionTranslationLoc, _opaqueSimpleDetailLightingLoc);
            if (drawn == 0) continue;
            visibleChunkCount += drawn;
            drawSubmissionCount++;
            _lastChunkDrawCalls++;
            _lastTotalDrawCalls++;
        }

        // Edge regions use a horizon-color fade; interior regions stay on the opaque shader.
        SetBlockLightingUniforms(_blockProgram, _blockSunLoc, _blockAmbientLoc,
            _blockDirectLoc, _blockSunColorLoc, _blockCameraLoc, _blockAtlasLoc,
            _blockAtmosphereLoc, camera, skyLighting);
        GL.Uniform1(_blockEdgeFadeHorizontalStartLoc, horizontalFadeStart);
        GL.Uniform1(_blockEdgeFadeHorizontalEndLoc, horizontalFadeEnd);
        GL.Uniform1(_blockEdgeFadeVerticalStartLoc, verticalFadeStart);
        GL.Uniform1(_blockEdgeFadeVerticalEndLoc, verticalFadeEnd);
        GL.Uniform1(_blockLodFadeEnabledLoc, 0);
        GL.Uniform1(_blockLodFadeStartSquaredLoc, lodFadeStartSquared);
        GL.Uniform1(_blockLodFadeEndSquaredLoc, lodFadeEndSquared);
        for (int regionIndex = 0; regionIndex < regionCount; regionIndex++)
        {
            RenderRegionEntry regionEntry = _frontToBackRegions[regionIndex];
            if (!IsRegionInFrustum(regionEntry.Region, frustum)) continue;
            if (IsRegionInsideFadeStart(regionEntry.Region, camera.Position,
                horizontalFadeStart, verticalFadeStart)) continue;
            if (_occludedRegions.Contains(regionEntry.Region)) continue;
            int drawn = DrawChunkRegion(regionEntry, residentChunks, frustum, viewProjection,
                camera.Position, lodFadeEndSquared, false, microvoxelLodEnabled,
                _blockModelViewProjectionLoc, _blockRegionTranslationLoc, _blockSimpleDetailLightingLoc);
            if (drawn == 0) continue;
            visibleChunkCount += drawn;
            drawSubmissionCount++;
            _lastChunkDrawCalls++;
            _lastTotalDrawCalls++;
        }

        // Microvoxel detail uses the original ordered-dither dissolve in the
        // fragment shader; opaque base blocks remain on their separate solid pass.
        GL.Uniform1(_blockLodFadeEnabledLoc, microvoxelLodEnabled ? 1 : 0);
        for (int regionIndex = 0; regionIndex < regionCount; regionIndex++)
        {
            RenderRegionEntry regionEntry = _frontToBackRegions[regionIndex];
            if (!IsRegionInFrustum(regionEntry.Region, frustum)) continue;
            if (_occludedRegions.Contains(regionEntry.Region)) continue;
            int drawn = DrawChunkRegion(regionEntry, residentChunks, frustum, viewProjection,
                camera.Position, lodFadeEndSquared, true, microvoxelLodEnabled,
                _blockModelViewProjectionLoc, _blockRegionTranslationLoc, _blockSimpleDetailLightingLoc);
            if (drawn == 0) continue;
            drawSubmissionCount++;
            _lastChunkDrawCalls++;
            _lastTotalDrawCalls++;
        }

        // Chunks with ray data are rendered exclusively by the DDA proxy pass;
        // the conventional mesh pass above is retained for chunks without it.
        (int rayDrawCalls, int rayChunkCount) =
            DrawRayVoxelInstances(viewProjection, camera, frustum, residentChunks, microvoxelLodEnabled, lodFadeStartSquared, lodFadeEndSquared, horizontalFadeStart, horizontalFadeEnd, verticalFadeStart, verticalFadeEnd, skyLighting.Item1, skyLighting.Item2, skyLighting.Item3, skyLighting.Item4);
        PublishChunkSubmissionMetrics(residentChunkCount,
            visibleChunkCount + rayChunkCount, drawSubmissionCount + rayDrawCalls);
        GL.BindVertexArray(0);
    }

    private void InitializeOcclusionResources()
    {
        // Software renderers pay more for query bookkeeping than they usually save.
        if (IsSoftwareRenderer) return;
        try
        {
            _occlusionBoxVao = GL.GenVertexArray();
            _occlusionBoxVbo = GL.GenBuffer();
            float[] vertices = CreateOcclusionBoxVertices();
            GL.BindVertexArray(_occlusionBoxVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, _occlusionBoxVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(vertices.Length * sizeof(float)),
                vertices, BufferUsageHint.StaticDraw);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false,
                3 * sizeof(float), IntPtr.Zero);
            GL.BindVertexArray(0);

            foreach (OcclusionQuerySlot slot in _occlusionQuerySlots)
            {
                slot.QueryId = GL.GenQuery();
                if (slot.QueryId == 0)
                    throw new InvalidOperationException("OpenGL did not allocate an occlusion query.");
            }
            _occlusionQueriesSupported = true;
        }
        catch
        {
            _occlusionQueriesSupported = false;
            foreach (OcclusionQuerySlot slot in _occlusionQuerySlots)
            {
                if (slot.QueryId != 0) { try { GL.DeleteQuery(slot.QueryId); } catch { } }
                slot.QueryId = 0;
                slot.Pending = false;
            }
            DeleteVertexArraySafe(ref _occlusionBoxVao);
            DeleteBufferSafe(ref _occlusionBoxVbo);
        }
    }

    private static float[] CreateOcclusionBoxVertices()
    {
        // Slightly expand the proxy beyond the region so tiny camera changes
        // cannot turn a previously occluded result into a visible sliver.
        const float min = -1f;
        const float max = 33f;
        Vector3 p000 = new(min, min, min), p100 = new(max, min, min);
        Vector3 p010 = new(min, max, min), p110 = new(max, max, min);
        Vector3 p001 = new(min, min, max), p101 = new(max, min, max);
        Vector3 p011 = new(min, max, max), p111 = new(max, max, max);
        var vertices = new List<float>(108);
        AddOcclusionQuad(vertices, p000, p010, p110, p100);
        AddOcclusionQuad(vertices, p001, p101, p111, p011);
        AddOcclusionQuad(vertices, p000, p100, p101, p001);
        AddOcclusionQuad(vertices, p010, p011, p111, p110);
        AddOcclusionQuad(vertices, p000, p001, p011, p010);
        AddOcclusionQuad(vertices, p100, p110, p111, p101);
        return vertices.ToArray();
    }

    private static void AddOcclusionQuad(List<float> vertices, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        AddOcclusionVertex(vertices, a); AddOcclusionVertex(vertices, b); AddOcclusionVertex(vertices, c);
        AddOcclusionVertex(vertices, a); AddOcclusionVertex(vertices, c); AddOcclusionVertex(vertices, d);
    }

    private static void AddOcclusionVertex(List<float> vertices, Vector3 p)
    {
        vertices.Add(p.X); vertices.Add(p.Y); vertices.Add(p.Z);
    }

    private void UpdateOcclusionView(RenderCameraState camera, Vector3 forward, float aspect,
        double renderDistance, double verticalRenderDistance, int renderWidth, int renderHeight)
    {
        Vector3 up = camera.Up.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Up) : Vector3.UnitY;
        bool changed = !_occlusionCameraInitialized ||
            (camera.Position - _occlusionCameraPosition).LengthSquared > 0.0025f ||
            Vector3.Dot(forward, _occlusionCameraForward) < 0.99998f ||
            Vector3.Dot(up, _occlusionCameraUp) < 0.99998f ||
            camera.Orthographic != _occlusionCameraOrthographic ||
            MathF.Abs(camera.FieldOfViewRadians - _occlusionCameraFov) > 0.0001f ||
            MathF.Abs(camera.OrthographicWidth - _occlusionCameraWidth) > 0.01f ||
            MathF.Abs(camera.NearPlane - _occlusionCameraNear) > 0.001f ||
            MathF.Abs(camera.FarPlane - _occlusionCameraFar) > 0.1f ||
            MathF.Abs(aspect - _occlusionAspect) > 0.001f ||
            renderWidth != _occlusionRenderWidth || renderHeight != _occlusionRenderHeight ||
            Math.Abs(renderDistance - _occlusionRenderDistance) > 0.5 ||
            Math.Abs(verticalRenderDistance - _occlusionVerticalDistance) > 0.5;
        if (!changed) return;

        Interlocked.Exchange(ref _occlusionViewStableSinceTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        InvalidateOcclusionResults();
        _occlusionCameraInitialized = true;
        _occlusionCameraPosition = camera.Position;
        _occlusionCameraForward = forward;
        _occlusionCameraUp = up;
        _occlusionCameraOrthographic = camera.Orthographic;
        _occlusionCameraFov = camera.FieldOfViewRadians;
        _occlusionCameraWidth = camera.OrthographicWidth;
        _occlusionCameraNear = camera.NearPlane;
        _occlusionCameraFar = camera.FarPlane;
        _occlusionAspect = aspect;
        _occlusionRenderWidth = renderWidth;
        _occlusionRenderHeight = renderHeight;
        _occlusionRenderDistance = renderDistance;
        _occlusionVerticalDistance = verticalRenderDistance;
    }

    private static bool IsRegionInFrustum(GraphicsRegionKey region, RenderFrustum frustum)
    {
        const float regionBoundingRadius = 27.713f;
        Vector3 center = new(region.X * 32f + 16f, region.Y * 32f + 16f, region.Z * 32f + 16f);
        return frustum.IntersectsSphere(center, regionBoundingRadius);
    }

    private void InvalidateOcclusionResults()
    {
        _occlusionEpoch++;
        _occludedRegions.Clear();
    }

    private void PollOcclusionQueries()
    {
        if (!_occlusionQueriesSupported) return;
        try
        {
            foreach (OcclusionQuerySlot slot in _occlusionQuerySlots)
            {
                if (!slot.Pending || slot.QueryId == 0) continue;
                GL.GetQueryObject(slot.QueryId, GetQueryObjectParam.QueryResultAvailable, out int available);
                if (available == 0) continue;

                GL.GetQueryObject(slot.QueryId, GetQueryObjectParam.QueryResult, out int samplesPassed);
                slot.Pending = false;
                if (slot.Epoch != _occlusionEpoch) continue;
                if (samplesPassed == 0) _occludedRegions.Add(slot.Region);
                else _occludedRegions.Remove(slot.Region);
            }
        }
        catch
        {
            DisableOcclusionQueries();
        }
    }

    private void TryIssueOcclusionQuery(GraphicsRegionKey region, int regionIndex, int regionCount,
        bool allowOcclusionQueries, Matrix4 view, Matrix4 projection, int restoreProgram, ref int queriesIssued)
    {
        if (!allowOcclusionQueries || !_occlusionQueriesSupported || queriesIssued >= MaxOcclusionQueriesPerFrame ||
            regionCount <= 0 || _occlusionBoxVao == 0)
            return;
        int scheduledOffset = (regionIndex - _occlusionQueryCursor + regionCount) % regionCount;
        if (scheduledOffset >= Math.Min(MaxOcclusionQueriesPerFrame, regionCount))
            return;

        foreach (OcclusionQuerySlot pending in _occlusionQuerySlots)
            if (pending.Pending && pending.Region == region) return;

        OcclusionQuerySlot? availableSlot = null;
        foreach (OcclusionQuerySlot slot in _occlusionQuerySlots)
            if (!slot.Pending && slot.QueryId != 0) { availableSlot = slot; break; }
        if (availableSlot is null) return;

        bool queryStarted = false;
        try
        {
            Matrix4 model = Matrix4.CreateTranslation(
                region.X * (float)ChunkRegionSize,
                region.Y * (float)ChunkRegionSize,
                region.Z * (float)ChunkRegionSize);
            GL.UseProgram(_lineProgram);
            GL.UniformMatrix4(_lineModelLoc, true, ref model);
            GL.UniformMatrix4(_lineViewLoc, true, ref view);
            GL.UniformMatrix4(_lineProjectionLoc, true, ref projection);
            GL.ColorMask(false, false, false, false);
            GL.DepthMask(false);
            GL.Enable(EnableCap.DepthTest);
            GL.BindVertexArray(_occlusionBoxVao);
            GL.BeginQuery(QueryTarget.AnySamplesPassed, availableSlot.QueryId);
            queryStarted = true;
            GL.DrawArrays(PrimitiveType.Triangles, 0, 36);
            GL.EndQuery(QueryTarget.AnySamplesPassed);
            queryStarted = false;

            availableSlot.Region = region;
            availableSlot.Epoch = _occlusionEpoch;
            availableSlot.Pending = true;
            queriesIssued++;
            _lastTotalDrawCalls++;
        }
        catch
        {
            if (queryStarted)
            {
                try { GL.EndQuery(QueryTarget.AnySamplesPassed); } catch { }
            }
            DisableOcclusionQueries();
        }
        finally
        {
            GL.ColorMask(true, true, true, true);
            GL.DepthMask(true);
            GL.UseProgram(restoreProgram);
            GL.BindVertexArray(_chunkVao);
        }
    }

    private void DisableOcclusionQueries()
    {
        _occlusionQueriesSupported = false;
        _occludedRegions.Clear();
        foreach (OcclusionQuerySlot slot in _occlusionQuerySlots)
            slot.Pending = false;
    }

    private static void SetBlockLightingUniforms(int program, int sunLoc, int ambientLoc,
        int directLoc, int sunColorLoc, int cameraLoc, int atlasLoc, int atmosphereLoc,
        RenderCameraState camera, (Vector3, float, float, Vector3) skyLighting)
    {
        GL.UseProgram(program);
        GL.Uniform3(sunLoc, skyLighting.Item1.X, skyLighting.Item1.Y, skyLighting.Item1.Z);
        GL.Uniform1(ambientLoc, skyLighting.Item2);
        GL.Uniform1(directLoc, skyLighting.Item3);
        GL.Uniform3(sunColorLoc, skyLighting.Item4.X, skyLighting.Item4.Y, skyLighting.Item4.Z);
        GL.Uniform3(cameraLoc, camera.Position.X, camera.Position.Y, camera.Position.Z);
        GL.Uniform1(atlasLoc, 0);
        GL.Uniform1(atmosphereLoc, 0);
    }

    private int DrawChunkRegion(RenderRegionEntry regionEntry, List<RenderChunkEntry> residentChunks,
        RenderFrustum frustum, Matrix4 viewProjection, Vector3 cameraPosition, float lodFadeEndSquared,
        bool drawMicroGeometry, bool microvoxelLodEnabled,
        int modelViewProjectionLoc, int regionTranslationLoc, int simpleDetailLightingLoc)
    {
        const float regionBoundingRadius = 27.713f;
        Vector3 regionCenter = new(
            regionEntry.Region.X * 32f + 16f,
            regionEntry.Region.Y * 32f + 16f,
            regionEntry.Region.Z * 32f + 16f);
        if (!frustum.IntersectsSphere(regionCenter, regionBoundingRadius))
            return 0;

        // Treat stale or malformed region metadata as an empty region rather than
        // allowing an index exception to abort the entire GL frame (including grid
        // and editor overlays).
        if (regionEntry.FirstChunkIndex < 0 || regionEntry.FirstChunkIndex >= residentChunks.Count ||
            regionEntry.ChunkCount <= 0 || regionEntry.ChunkCount > residentChunks.Count - regionEntry.FirstChunkIndex)
            return 0;

        int drawCount = 0;
        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunkEntry = residentChunks[regionEntry.FirstChunkIndex + i];
            // The DDA pass owns all voxel surfaces for this chunk. Drawing its
            // coarse legacy mesh as well would occlude higher-resolution shape hits.
            if (_rayVoxelInstanceChunks.ContainsKey((chunkEntry.ChunkX, chunkEntry.ChunkY, chunkEntry.ChunkZ)))
                continue;
            Vector3 chunkCenter = new(
                chunkEntry.ChunkX * 16f + 8f,
                chunkEntry.ChunkY * 16f + 8f,
                chunkEntry.ChunkZ * 16f + 8f);
            if (!frustum.IntersectsSphere(chunkCenter, 13.8565f)) continue;
            int baseIndexCount = chunkEntry.Mesh.BaseIndexCount;
            int microIndexCount = chunkEntry.Mesh.IndexCount - baseIndexCount;
            if (drawMicroGeometry)
            {
                // Keep detail submitted until the shader's smooth fade has completed.
                // Base block geometry and its silhouette remain intact.
                Vector3 cameraDelta = chunkCenter - cameraPosition;
                float conservativeEnd = MathF.Sqrt(lodFadeEndSquared) + 13.8565f;
                if ((microvoxelLodEnabled && cameraDelta.LengthSquared > conservativeEnd * conservativeEnd) ||
                    microIndexCount <= 0) continue;
                _multiDrawCounts[drawCount] = microIndexCount;
                _multiDrawOffsets[drawCount] = new IntPtr(checked((long)baseIndexCount * sizeof(uint)));
            }
            else
            {
                if (baseIndexCount <= 0) continue;
                _multiDrawCounts[drawCount] = baseIndexCount;
                _multiDrawOffsets[drawCount] = IntPtr.Zero;
            }
            _multiDrawBaseVertices[drawCount] = chunkEntry.Mesh.BaseVertex;
            drawCount++;
        }
        if (drawCount == 0) return 0;

        Matrix4 modelViewProjection = regionEntry.RegionModel * viewProjection;
        GL.UniformMatrix4(modelViewProjectionLoc, true, ref modelViewProjection);
        GL.Uniform3(regionTranslationLoc,
            regionEntry.Region.X * (float)ChunkRegionSize,
            regionEntry.Region.Y * (float)ChunkRegionSize,
            regionEntry.Region.Z * (float)ChunkRegionSize);
        GL.Uniform1(simpleDetailLightingLoc, drawMicroGeometry ? 1 : 0);
        GL.MultiDrawElementsBaseVertex(PrimitiveType.Triangles,
            _multiDrawCounts, DrawElementsType.UnsignedInt,
            _multiDrawOffsets, drawCount, _multiDrawBaseVertices);
        if (!drawMicroGeometry)
            DrawRegionInstances(regionEntry, residentChunks, frustum, cameraPosition, lodFadeEndSquared, microvoxelLodEnabled);
        return drawCount;
    }

    private static bool IsRegionInsideFadeStart(GraphicsRegionKey region, Vector3 cameraPosition,
        float horizontalFadeStart, float verticalFadeStart)
    {
        const float boundingRadius = 27.713f;
        Vector3 center = new(region.X * 32f + 16f, region.Y * 32f + 16f, region.Z * 32f + 16f);
        Vector3 delta = center - cameraPosition;
        float horizontalDistance = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
        return horizontalDistance + boundingRadius <= horizontalFadeStart &&
               MathF.Abs(delta.Y) + boundingRadius <= verticalFadeStart;
    }

    private void PublishChunkSubmissionMetrics(int candidates, int residentMeshes, int drawSubmissions)
    {
        Volatile.Write(ref _lastChunkCandidateCount, candidates);
        Volatile.Write(ref _lastChunkResidentTestCount, residentMeshes);
        Volatile.Write(ref _lastChunkDrawSubmissionCount, drawSubmissions);
    }

    private void DrawPreviewSurfaces(Matrix4 view, Matrix4 projection)
    {
        if (_previewVertexCount <= 0 || _previewVao == 0) return;
        // Preview geometry is a bold black wireframe, depth-tested against the
        // world so it outlines the selected target without painting through blocks.
        GL.Enable(EnableCap.DepthTest);
        GL.Disable(EnableCap.Blend);
        GL.DepthMask(false);
        GL.LineWidth(3.5f);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        GL.BindVertexArray(_previewVao);
        GL.DrawArrays(PrimitiveType.Lines, 0, _previewVertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.LineWidth(1f);
        GL.DepthMask(true);
    }

    private void DrawSelectionFill(Matrix4 view, Matrix4 projection)
    {
        if (_selectionFillVertexCount <= 0 || _selectionFillVao == 0) return;
        // The original selection volume is intentionally visible through blocks.
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        GL.BindVertexArray(_selectionFillVao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, _selectionFillVertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.Enable(EnableCap.DepthTest);
    }

    private void DrawOverlayLines(Matrix4 view, Matrix4 projection)
    {
        if (_overlayLineVertexCount <= 0 || _overlayLineVao == 0) return;
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.LineWidth(2.25f);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        GL.BindVertexArray(_overlayLineVao);
        GL.DrawArrays(PrimitiveType.Lines, 0, _overlayLineVertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.LineWidth(1f);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.Enable(EnableCap.DepthTest);
    }

    private void DrawParticles(RenderCameraState camera, Matrix4 view, Matrix4 projection,
        double renderDistance, double verticalRenderDistance)
    {
        int sourceCount = Math.Min(_particleFrameCount, MaxParticleInstances);
        if (sourceCount == 0 || _particleVao == 0) return;

        // Keep particles inside the same horizontal and vertical fade envelope as
        // chunk geometry, so edit debris cannot remain visible beyond fading terrain.
        float horizontalFadeEnd = Math.Max(1f, (float)renderDistance);
        float verticalFadeEnd = Math.Max(1f, (float)verticalRenderDistance);
        float horizontalFadeStart = Math.Max(0f, horizontalFadeEnd - ChunkEdgeFadeWidth);
        float verticalFadeStart = Math.Max(0f, verticalFadeEnd - ChunkEdgeFadeWidth);
        int visible = 0;
        for (int i = 0; i < sourceCount; i++)
        {
            var p = _particleFrameSnapshot[i];
            float dx = p.X - camera.Position.X;
            float dy = MathF.Abs(p.Y - camera.Position.Y);
            float dz = p.Z - camera.Position.Z;
            float horizontalDistance = MathF.Sqrt(dx * dx + dz * dz);
            float horizontalFade = CalculateDistanceFade(horizontalDistance, horizontalFadeStart, horizontalFadeEnd);
            float verticalFade = CalculateDistanceFade(dy, verticalFadeStart, verticalFadeEnd);
            float alpha = p.Alpha * Math.Min(horizontalFade, verticalFade);
            if (alpha <= 0.001f) continue;

            int o = visible * ParticleFloatsPerInstance;
            _particleUploadScratch[o] = p.X; _particleUploadScratch[o + 1] = p.Y; _particleUploadScratch[o + 2] = p.Z;
            _particleUploadScratch[o + 3] = p.Size;
            _particleUploadScratch[o + 4] = p.R; _particleUploadScratch[o + 5] = p.G; _particleUploadScratch[o + 6] = p.B; _particleUploadScratch[o + 7] = alpha;
            _particleUploadScratch[o + 8] = p.RotationX; _particleUploadScratch[o + 9] = p.RotationY; _particleUploadScratch[o + 10] = p.RotationZ;
            visible++;
        }
        if (visible == 0) return;

        GL.BindVertexArray(_particleVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _particleInstanceVbo);
        int particleUploadBytes = visible * ParticleFloatsPerInstance * sizeof(float);
        OrphanAndUploadArrayBuffer(
            MaxParticleInstances * ParticleFloatsPerInstance * sizeof(float),
            particleUploadBytes, _particleUploadScratch);
        _lastUploadedBytes += particleUploadBytes;
        GL.UseProgram(_particleProgram);
        GL.UniformMatrix4(_particleViewLoc, true, ref view);
        GL.UniformMatrix4(_particleProjectionLoc, true, ref projection);
        GL.Enable(EnableCap.DepthTest);
        bool hasTransparentParticles = false;
        for (int i = 0; i < visible; i++)
            if (_particleUploadScratch[i * ParticleFloatsPerInstance + 7] < 0.999f) { hasTransparentParticles = true; break; }
        GL.DepthMask(!hasTransparentParticles);
        if (hasTransparentParticles)
        {
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        }
        else GL.Disable(EnableCap.Blend);
        GL.DrawArraysInstanced(PrimitiveType.Triangles, 0, 36, visible);
        _lastTotalDrawCalls++;
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.BindVertexArray(0);
    }

    private static float CalculateDistanceFade(float distance, float fadeStart, float fadeEnd)
    {
        if (distance <= fadeStart) return 1f;
        if (distance >= fadeEnd) return 0f;
        float t = Math.Clamp((distance - fadeStart) / Math.Max(0.001f, fadeEnd - fadeStart), 0f, 1f);
        return 1f - t * t * (3f - 2f * t);
    }

    private void RequestGridPreparation(float gridAnchorX, float gridAnchorZ,
        double renderDistance, int requestedDetail, bool showGrid, bool drawFloor, bool drawVoid, bool cacheRegions)
    {
        int detail = Math.Clamp(requestedDetail, 0, 2);
        int cameraChunkX = (int)MathF.Floor(gridAnchorX / 16f);
        int cameraChunkZ = (int)MathF.Floor(gridAnchorZ / 16f);
        // The editor grid is exactly one 16x16 chunk around the active position.
        int regionChunkSpan = 1;
        int anchorChunkX = cameraChunkX;
        int anchorChunkZ = cameraChunkZ;

        if (!showGrid && !drawFloor && !drawVoid)
        {
            _requestedGridAnchorChunkX = anchorChunkX;
            _requestedGridAnchorChunkZ = anchorChunkZ;
            _requestedGridDetail = detail;
            _requestedGridRegionChunkSpan = regionChunkSpan;
            _requestedGridShowGrid = false;
            _requestedGridRenderDistance = renderDistance;
            _requestedGridFloor = false;
            _requestedGridVoid = false;
            _gridColorVertexCount = 0;
            _floorVertexCount = 0;
            _voidVertexCount = 0;
            return;
        }
        bool sameVisibility = _requestedGridShowGrid == showGrid;
        bool sameDistance = Math.Abs(_requestedGridRenderDistance - renderDistance) < 0.5;
        bool sameFloor = _requestedGridFloor == drawFloor;
        bool sameVoid = _requestedGridVoid == drawVoid;
        bool sameVisibleGrid = !showGrid ||
            (_requestedGridAnchorChunkX == anchorChunkX && _requestedGridAnchorChunkZ == anchorChunkZ &&
             _requestedGridDetail == detail);
        bool sameRegion = _requestedGridAnchorChunkX == anchorChunkX && _requestedGridAnchorChunkZ == anchorChunkZ;
        bool sameCacheSpan = _requestedGridRegionChunkSpan == regionChunkSpan;
        if (sameVisibility && sameDistance && sameFloor && sameVoid && sameRegion && sameCacheSpan && sameVisibleGrid) return;


        _requestedGridAnchorChunkX = anchorChunkX;
        _requestedGridAnchorChunkZ = anchorChunkZ;
        _requestedGridDetail = detail;
        _requestedGridRegionChunkSpan = regionChunkSpan;
        _requestedGridShowGrid = showGrid;
        _requestedGridRenderDistance = renderDistance;
        _requestedGridFloor = drawFloor;
        _requestedGridVoid = drawVoid;
        Interlocked.Increment(ref _gridPreparationRequestCount);
        _renderPreparation.RequestGrid(anchorChunkX * 16f, anchorChunkZ * 16f,
            detail, showGrid, renderDistance, regionChunkSpan, drawFloor, drawVoid);
    }

    private static int FloorToMultiple(int value, int multiple)
    {
        int remainder = value % multiple;
        if (remainder < 0) remainder += multiple;
        return value - remainder;
    }

    private void ProcessPendingGridPreparation()
    {
        if (!_renderPreparation.HasCompleted) return;
        if (!_renderPreparation.TryTakeCompleted(out var result)) return;
        if (result.FloorVertices is { } floorVertices)
        {
            _floorVertexCount = floorVertices.Length > 0 ? UploadPositionBuffer(_floorVao, _floorVbo, floorVertices) : 0;
            if (_floorVertexCount > 0) _lastUploadedBytes += (long)floorVertices.Length * sizeof(float);
        }
        if (result.VoidVertices is { } voidVertices)
        {
            _voidVertexCount = voidVertices.Length > 0 ? UploadPositionBuffer(_voidVao, _voidVbo, voidVertices) : 0;
            if (_voidVertexCount > 0) _lastUploadedBytes += (long)voidVertices.Length * sizeof(float);
        }
        _gridStaticVertexOffset = result.StaticVertexOffset;
        UploadGridColorBuffer(result.Vertices);
        Interlocked.Increment(ref _gridBufferUploadCount);
        _lastGridBuildMilliseconds = result.BuildMilliseconds;
    }

    private void UploadGridColorBuffer(float[] vertices)
    {
        _gridColorVertexCount = vertices.Length / 7;
        if (_gridColorVertexCount == 0 || _gridColorVao == 0 || _gridColorVbo == 0) return;
        int bytes = checked(vertices.Length * sizeof(float));
        GL.BindVertexArray(_gridColorVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _gridColorVbo);
        if (bytes > _gridColorCapacityBytes)
            _gridColorCapacityBytes = Math.Max(bytes, Math.Max(4096, _gridColorCapacityBytes * 2));
        OrphanAndUploadArrayBuffer(_gridColorCapacityBytes, bytes, vertices);
        GL.BindVertexArray(0);
        _lastUploadedBytes += bytes;
    }

    private static int UploadPositionBuffer(int vao, int vbo, float[] vertices)
    {
        if (vao == 0 || vbo == 0 || vertices.Length < 3) return 0;
        if (vertices.Length % 3 != 0)
            throw new ArgumentException("Position buffer must contain complete XYZ vertices.", nameof(vertices));

        GL.BindVertexArray(vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
        GL.BufferData(BufferTarget.ArrayBuffer,
            (IntPtr)(vertices.Length * sizeof(float)), vertices, BufferUsageHint.StaticDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
        GL.BindVertexArray(0);

        return vertices.Length / 3;
    }

    private static int CreateProgram(string vertexSource, string fragmentSource)
    {
        int vertex = CompileShader(ShaderType.VertexShader, vertexSource);
        int fragment = CompileShader(ShaderType.FragmentShader, fragmentSource);
        int program = GL.CreateProgram();
        GL.AttachShader(program, vertex);
        GL.AttachShader(program, fragment);
        GL.LinkProgram(program);
        GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linked);
        string log = GL.GetProgramInfoLog(program);
        GL.DetachShader(program, vertex); GL.DetachShader(program, fragment);
        GL.DeleteShader(vertex); GL.DeleteShader(fragment);
        if (linked == 0) throw new InvalidOperationException($"OpenGL shader link failed: {log}");
        return program;
    }

    private static int CompileShader(ShaderType type, string source)
    {
        int shader = GL.CreateShader(type);
        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out int compiled);
        string log = GL.GetShaderInfoLog(shader);
        if (compiled == 0)
        {
            GL.DeleteShader(shader);
            throw new InvalidOperationException($"OpenGL {type} compilation failed: {log}");
        }
        return shader;
    }

    public void ReleaseGraphicsResourcesOnContextThread()
    {
        if (_graphicsResourcesReleased) return;

        // This method is called only by RenderBackendCoordinator while the OpenGL
        // context is current on its owner thread. Delete every API object here;
        // CPU-only Dispose deliberately does not issue GL commands.
        foreach (var slot in _gpuQuerySlots)
        {
            if (slot.QueryId != 0)
            {
                try { GL.DeleteQuery(slot.QueryId); } catch { }
                slot.QueryId = 0;
            }
            slot.Pending = false;
        }
        foreach (OcclusionQuerySlot slot in _occlusionQuerySlots)
        {
            if (slot.QueryId != 0)
            {
                try { GL.DeleteQuery(slot.QueryId); } catch { }
                slot.QueryId = 0;
            }
            slot.Pending = false;
        }
        _gpuTimerQueriesSupported = false;
        _occlusionQueriesSupported = false;
        _occludedRegions.Clear();
        DeleteVertexArraySafe(ref _occlusionBoxVao);
        DeleteBufferSafe(ref _occlusionBoxVbo);

        ReleaseInstancingResources();
        foreach (var mesh in _chunks.Values)
            AccountChunkMeshRemoval(mesh);
        _chunks.Clear();
        _residentChunks.Clear();
        _residentRegions.Clear();
        _frontToBackRegions.Clear();
        DeleteVertexArraySafe(ref _chunkVao);
        DeleteBufferSafe(ref _chunkVbo);
        DeleteBufferSafe(ref _chunkEbo);
        MemoryBudget.AddGpu(-((long)_chunkVertexBufferCapacityBytes + _chunkIndexBufferCapacityBytes));
        _chunkVertexBufferCapacityBytes = 0;
        _chunkIndexBufferCapacityBytes = 0;
        Interlocked.Exchange(ref _residentChunkIndexBufferBytes, 0);
        _chunkVertexRanges.Reset();
        DeleteVertexArraySafe(ref _particleVao);
        DeleteBufferSafe(ref _particleCubeVbo);
        DeleteBufferSafe(ref _particleInstanceVbo);
        DeleteVertexArraySafe(ref _gridColorVao);
        DeleteBufferSafe(ref _gridColorVbo);
        DeleteVertexArraySafe(ref _floorVao);
        DeleteBufferSafe(ref _floorVbo);
        DeleteVertexArraySafe(ref _voidVao);
        DeleteBufferSafe(ref _voidVbo);
        DeleteVertexArraySafe(ref _presentVao);
        DeleteVertexArraySafe(ref _overlayLineVao);
        DeleteBufferSafe(ref _overlayLineVbo);
        DeleteVertexArraySafe(ref _previewVao);
        DeleteBufferSafe(ref _previewVbo);
        DeleteVertexArraySafe(ref _selectionFillVao);
        DeleteBufferSafe(ref _selectionFillVbo);

        DeleteTextureSafe(ref _atlasTexture);
        try { DeleteScaledFramebufferResources(); } catch { }

        _skyboxMesh?.Dispose();
        _skyboxMesh = null;
        DeleteProgramSafe(ref _rayVoxelProgram);
        DeleteProgramSafe(ref _blockProgram);
        DeleteProgramSafe(ref _blockOpaqueProgram);
        DeleteProgramSafe(ref _lineProgram);
        DeleteProgramSafe(ref _particleProgram);
        DeleteProgramSafe(ref _overlayProgram);
        DeleteProgramSafe(ref _presentProgram);

        _floorVertexCount = 0;
        _voidVertexCount = 0;
        _gridColorVertexCount = 0;
        _overlayLineVertexCount = 0;
        _previewVertexCount = 0;
        _selectionFillVertexCount = 0;
        _particleFrameCount = 0;
        _initialized = false;
        Volatile.Write(ref _presentationFramebufferCaptured, 0);
        Interlocked.Exchange(ref _presentationFramebufferRefreshPending, 1);
        _graphicsResourcesReleased = true;
    }

    private static void DeleteVertexArraySafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteVertexArray(id); } catch { }
        id = 0;
    }

    private static void DeleteBufferSafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteBuffer(id); } catch { }
        id = 0;
    }

    private static void DeleteTextureSafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteTexture(id); } catch { }
        id = 0;
    }

    private static void DeleteProgramSafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteProgram(id); } catch { }
        id = 0;
    }

    public void Dispose()
    {
        _disposed = true;
        _renderPreparation.WorkCompleted -= _renderPreparationReadyHandler;
        _renderPreparation.Dispose();
        // Context-dependent GL objects are released by ReleaseGraphicsResourcesOnContextThread
        // before normal window shutdown. If WPF misses that callback, context destruction reclaims them.
        lock (_commandSync)
        {
            _pendingChunkUploads.Clear();
            _pendingChunkRemovals.Clear();
            _residentChunks.Clear();
            _residentRegions.Clear();
            Volatile.Write(ref _particleInstanceCount, 0);
            _particleFrameCount = 0;
            Volatile.Write(ref _pendingGpuWork, 0);
            _pendingOverlayLines = Array.Empty<float>();
            _pendingPreviewSurfaces = Array.Empty<float>();
            _pendingSelectionFill = Array.Empty<float>();
        }
        foreach (var mesh in _chunks.Values)
            AccountChunkMeshRemoval(mesh);
        _chunks.Clear();
        _residentChunks.Clear();
        _residentRegions.Clear();
    }

    private static int NextChunkBufferCapacity(int requiredBytes)
    {
        int capacity = 256;
        while (capacity < requiredBytes && capacity <= int.MaxValue / 2) capacity *= 2;
        return Math.Max(requiredBytes, capacity);
    }

    private static int NextBufferCapacity(int requiredBytes)
    {
        int capacity = 256 * 1024;
        while (capacity < requiredBytes && capacity <= int.MaxValue / 2) capacity *= 2;
        return Math.Max(requiredBytes, capacity);
    }

    private readonly record struct GraphicsRegionKey(int X, int Y, int Z);
    private readonly record struct RenderChunkEntry(
        GraphicsRegionKey Region, Matrix4 RegionModel, int ChunkX, int ChunkY, int ChunkZ, ChunkGpuMesh Mesh);
    private readonly record struct RenderRegionEntry(GraphicsRegionKey Region, Matrix4 RegionModel, int FirstChunkIndex, int ChunkCount);
    private sealed record ChunkGpuMesh(int VertexOffsetBytes, int VertexCount,
        int IndexCount, int BaseIndexCount, int VertexCapacityBytes)
    {
        public int BaseVertex => VertexOffsetBytes / PackedVoxelVertexBuilder.Stride;
    }

    private const string PresentVertexShader = """
        #version 330 core
        out vec2 vUv;
        void main()
        {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
            vUv = p;
            gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    private const string PresentFragmentShader = """
        #version 330 core
        in vec2 vUv;
        uniform sampler2D uSource;
        out vec4 FragColor;
        void main() { FragColor = texture(uSource, vUv); }
        """;

    private const string BlockVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPackedPosition;
        layout(location=1) in float aNormalIndex;
        layout(location=2) in vec2 aPackedUv;
        layout(location=3) in float aLayer;
        layout(location=4) in float aAo;
        layout(location=5) in float aSunlight;
        layout(location=6) in float aBlockLight;
        layout(location=7) in vec3 iOffset;
        layout(location=8) in float iLayer;
        layout(location=9) in vec2 iLight;
        uniform mat4 uModelViewProjection;
        uniform vec3 uRegionTranslation;
        uniform vec3 uSunDirection;
        out vec3 vNormal;
        out vec3 vWorldPosition;
        out vec2 vUv;
        out float vLayer;
        out float vAo;
        out float vSun;
        out float vSunlight;
        out float vBlockLight;
        vec3 DecodeNormal(float packedNormal)
        {
            int normalIndex = int(packedNormal + 0.5);
            if (normalIndex == 0) return vec3(0.0, 1.0, 0.0);
            if (normalIndex == 1) return vec3(0.0, -1.0, 0.0);
            if (normalIndex == 2) return vec3(1.0, 0.0, 0.0);
            if (normalIndex == 3) return vec3(-1.0, 0.0, 0.0);
            if (normalIndex == 4) return vec3(0.0, 0.0, 1.0);
            return vec3(0.0, 0.0, -1.0);
        }
        void main()
        {
            vec3 regionPosition = aPackedPosition * 32.0 + iOffset;
            vWorldPosition = regionPosition + uRegionTranslation;
            gl_Position = vec4(regionPosition, 1.0) * uModelViewProjection;
            vNormal = DecodeNormal(aNormalIndex);
            vUv = aPackedUv * 16.0;
            vLayer = aLayer + iLayer;
            vAo = aAo;
            vSun = max(dot(vNormal, normalize(uSunDirection)), 0.0);
            vSunlight = aSunlight - iLight.x;
            vBlockLight = max(aBlockLight, iLight.y);
        }
        """;

    private const string BlockFragmentShader = """
        #version 330 core
        in vec3 vNormal;
        in vec3 vWorldPosition;
        in vec2 vUv;
        in float vLayer;
        in float vAo;
        in float vSun;
        in float vSunlight;
        in float vBlockLight;
        uniform sampler2DArray uAtlas;
        uniform vec3 uCameraPosition;
        uniform int uAtmosphereEnabled;
        uniform int uSimpleDetailLighting;
        uniform float uEdgeFadeHorizontalStart;
        uniform float uEdgeFadeHorizontalEnd;
        uniform float uEdgeFadeVerticalStart;
        uniform float uEdgeFadeVerticalEnd;
        uniform float uLodFadeStartSquared;
        uniform float uLodFadeEndSquared;
        uniform int uLodFadeEnabled;
        uniform float uAmbientIntensity;
        uniform float uDirectIntensity;
        uniform vec3 uSunColor;
        uniform float uAtmosphereStartSquared;
        uniform float uAtmosphereEndSquared;
        out vec4 FragColor;
        float Bayer4Threshold(ivec2 cell)
        {
            int x = (cell.x % 4 + 4) % 4;
            int y = (cell.y % 4 + 4) % 4;
            const float matrix[16] = float[16](
                0.0, 8.0, 2.0, 10.0,
                12.0, 4.0, 14.0, 6.0,
                3.0, 11.0, 1.0, 9.0,
                15.0, 7.0, 13.0, 5.0);
            return (matrix[y * 4 + x] + 0.5) / 16.0;
        }
        void main()
        {
            vec4 texel = texture(uAtlas, vec3(vUv, vLayer));
            vec3 litColor;
            if (uSimpleDetailLighting != 0)
            {
                // Microvoxel detail keeps only a fixed ambient floor and one
                // directional face term; it skips AO, skylight, and block-light work.
                litColor = texel.rgb * (0.72 + 0.28 * vSun);
            }
            else
            {
                float faceLight = max(0.0, uAmbientIntensity + uDirectIntensity * vSun);
                float ambientOcclusion = mix(0.82, 1.0, clamp(vAo, 0.0, 1.0));
                float ambientExposure = mix(0.04, 1.0, clamp(vSunlight, 0.0, 1.0));
                float faceOrientationLight = mix(0.62, 1.0, clamp(vNormal.y * 0.5 + 0.5, 0.0, 1.0));
                float rawBlockLight = faceLight * ambientOcclusion * ambientExposure * faceOrientationLight;
                rawBlockLight = max(rawBlockLight, vBlockLight * 0.96);
                float lightStep = floor(clamp((rawBlockLight - 0.04) / 0.96, 0.0, 1.0) * 7.0 + 0.5) / 7.0;
                float blockLight = 0.04 + lightStep * 0.96;
                float warmSun = clamp(uDirectIntensity * vSun * 0.40, 0.0, 0.40);
                vec3 lightTint = mix(vec3(1.0), vec3(1.0, 0.86, 0.68), clamp(vBlockLight * 0.55, 0.0, 0.55));
                litColor = texel.rgb * blockLight * mix(vec3(1.0), uSunColor, warmSun) * lightTint;
            }
            vec3 cameraDelta = vWorldPosition - uCameraPosition;
            float distanceSquared = dot(cameraDelta, cameraDelta);
            vec3 horizonHaze = vec3(0.70, 0.81, 0.89);
            if (uAtmosphereEnabled != 0)
            {
                float atmosphericFade = smoothstep(uAtmosphereStartSquared, uAtmosphereEndSquared, distanceSquared);
                litColor = mix(litColor, horizonHaze, atmosphericFade);
            }
            float horizontalDistance = length(cameraDelta.xz);
            float verticalDistance = abs(cameraDelta.y);
            float horizontalFade = 1.0 - smoothstep(
                uEdgeFadeHorizontalStart, uEdgeFadeHorizontalEnd, horizontalDistance);
            float verticalFade = 1.0 - smoothstep(
                uEdgeFadeVerticalStart, uEdgeFadeVerticalEnd, verticalDistance);
            float edgeFade = min(horizontalFade, verticalFade);
            float lodFade = uLodFadeEnabled != 0
                ? 1.0 - smoothstep(uLodFadeStartSquared, uLodFadeEndSquared, distanceSquared)
                : 1.0;
            // Restore the original chunk fade-in/fade-out: ordered screen-space
            // dithering removes fragments at the render-distance boundary. Do not
            // tint disappearing terrain toward the pale horizon color.
            float combinedFade = min(edgeFade, lodFade);
            // Anchor the dissolve pattern in world space. Screen-space dithering changes
            // as the camera moves, making distant block faces shimmer and flicker.
            vec3 absNormal = abs(normalize(vNormal));
            vec2 fadeCell = absNormal.y >= absNormal.x && absNormal.y >= absNormal.z
                ? vWorldPosition.xz
                : (absNormal.x >= absNormal.z ? vWorldPosition.zy : vWorldPosition.xy);
            float dither = Bayer4Threshold(ivec2(floor(fadeCell * 4.0)));
            if (dither >= combinedFade) discard;
            FragColor = vec4(litColor, texel.a);
        }
        """;

    private const string BlockOpaqueFragmentShader = """
        #version 330 core
        in vec3 vNormal;
        in vec3 vWorldPosition;
        in vec2 vUv;
        in float vLayer;
        in float vAo;
        in float vSun;
        in float vSunlight;
        in float vBlockLight;
        uniform sampler2DArray uAtlas;
        uniform vec3 uCameraPosition;
        uniform int uAtmosphereEnabled;
        uniform int uSimpleDetailLighting;
        uniform float uAmbientIntensity;
        uniform float uDirectIntensity;
        uniform vec3 uSunColor;
        uniform float uAtmosphereStartSquared;
        uniform float uAtmosphereEndSquared;
        out vec4 FragColor;
        void main()
        {
            vec4 texel = texture(uAtlas, vec3(vUv, vLayer));
            vec3 litColor;
            if (uSimpleDetailLighting != 0)
            {
                litColor = texel.rgb * (0.72 + 0.28 * vSun);
            }
            else
            {
                float faceLight = max(0.0, uAmbientIntensity + uDirectIntensity * vSun);
                float ambientOcclusion = mix(0.82, 1.0, clamp(vAo, 0.0, 1.0));
                float ambientExposure = mix(0.04, 1.0, clamp(vSunlight, 0.0, 1.0));
                float faceOrientationLight = mix(0.62, 1.0, clamp(vNormal.y * 0.5 + 0.5, 0.0, 1.0));
                float rawBlockLight = faceLight * ambientOcclusion * ambientExposure * faceOrientationLight;
                rawBlockLight = max(rawBlockLight, vBlockLight * 0.96);
                float lightStep = floor(clamp((rawBlockLight - 0.04) / 0.96, 0.0, 1.0) * 7.0 + 0.5) / 7.0;
                float blockLight = 0.04 + lightStep * 0.96;
                float warmSun = clamp(uDirectIntensity * vSun * 0.40, 0.0, 0.40);
                vec3 lightTint = mix(vec3(1.0), vec3(1.0, 0.86, 0.68), clamp(vBlockLight * 0.55, 0.0, 0.55));
                litColor = texel.rgb * blockLight * mix(vec3(1.0), uSunColor, warmSun) * lightTint;
            }
            vec3 cameraDelta = vWorldPosition - uCameraPosition;
            float distanceSquared = dot(cameraDelta, cameraDelta);
            if (uAtmosphereEnabled != 0)
            {
                float atmosphericFade = smoothstep(uAtmosphereStartSquared, uAtmosphereEndSquared, distanceSquared);
                vec3 horizonHaze = vec3(0.70, 0.81, 0.89);
                litColor = mix(litColor, horizonHaze, atmosphericFade);
            }
            FragColor = vec4(litColor, texel.a);
        }
        """;

    private const string ParticleVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPosition;
        layout(location=1) in vec3 iPosition;
        layout(location=2) in float iSize;
        layout(location=3) in vec4 iColor;
        layout(location=4) in vec3 iRotation;
        uniform mat4 uView;
        uniform mat4 uProjection;
        out vec4 vColor;
        vec3 rotateParticle(vec3 p, vec3 r)
        {
            float cx=cos(r.x), sx=sin(r.x), cy=cos(r.y), sy=sin(r.y), cz=cos(r.z), sz=sin(r.z);
            vec3 q = vec3(p.x, p.y*cx-p.z*sx, p.y*sx+p.z*cx);
            q = vec3(q.x*cy+q.z*sy, q.y, -q.x*sy+q.z*cy);
            return vec3(q.x*cz-q.y*sz, q.x*sz+q.y*cz, q.z);
        }
        void main()
        {
            vec3 worldPosition = iPosition + rotateParticle(aPosition * iSize, iRotation);
            gl_Position = vec4(worldPosition, 1.0) * uView * uProjection;
            vColor = iColor;
        }
        """;

    private const string ParticleFragmentShader = """
        #version 330 core
        in vec4 vColor;
        out vec4 FragColor;
        void main() { FragColor = vColor; }
        """;

    private const string OverlayVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPosition;
        layout(location=1) in vec4 aColor;
        uniform mat4 uView;
        uniform mat4 uProjection;
        out vec4 vColor;
        out vec3 vWorldPosition;
        void main()
        {
            gl_Position = vec4(aPosition, 1.0) * uView * uProjection;
            vColor = aColor;
            vWorldPosition = aPosition;
        }
        """;

    private const string OverlayFragmentShader = """
        #version 330 core
        in vec4 vColor;
        in vec3 vWorldPosition;
        uniform int uDistanceFadeEnabled;
        uniform vec3 uFadeOrigin;
        uniform float uFadeStartSquared;
        uniform float uFadeEndSquared;
        out vec4 FragColor;
        void main()
        {
            float fade = 1.0;
            if (uDistanceFadeEnabled != 0)
            {
                vec3 delta = vWorldPosition - uFadeOrigin;
                float distanceSquared = dot(delta, delta);
                fade = 1.0 - smoothstep(uFadeStartSquared, uFadeEndSquared, distanceSquared);
            }
            FragColor = vec4(vColor.rgb, vColor.a * fade);
        }
        """;

    private const string LineVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPosition;
        uniform mat4 uModel;
        uniform mat4 uView;
        uniform mat4 uProjection;
        void main() { gl_Position = vec4(aPosition, 1.0) * uModel * uView * uProjection; }
        """;

    private const string LineFragmentShader = """
        #version 330 core
        uniform vec4 uColor;
        out vec4 FragColor;
        void main() { FragColor = uColor; }
        """;
}
