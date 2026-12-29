namespace VoxelForge.Native;

internal readonly record struct RenderOptimizationSettings(
    bool CacheGridRegions = true,
    bool PixelCrispUpscaling = true,
    bool AmbientOcclusion = true,
    bool SunlightShading = true,
    bool AtmosphericFade = false,
    bool NearestBlockTextures = true,
    bool EdgeDots = true,
    bool SmoothFarTextures = false);

internal readonly record struct RenderQualitySettings(
    bool ShowGrid,
    int GridDetail,
    bool DrawVoidPass = true,
    bool DrawFloorPass = true,
    bool DrawGridPass = true,
    bool DrawChunkPass = true,
    bool DrawSkyPass = true,
    bool DrawParticlePass = true,
    bool DrawEditorOverlays = true);

internal readonly record struct RenderFrameMetrics(
    double CpuMilliseconds,
    long AllocatedBytes,
    double GridBuildMilliseconds,
    int GridVertices,
    int ChunkDrawCalls,
    int TotalDrawCalls,
    long UploadedBytes,
    float InternalRenderScale,
    double GpuMilliseconds,
    int GpuSamplesCompleted,
    bool GpuTimingSupported,
    double FrameCallbackIntervalMilliseconds,
    double UploadCpuMilliseconds,
    double GridUploadCpuMilliseconds,
    double PresentCpuMilliseconds,
    double SkyPassCpuMilliseconds,
    double ParticlePassCpuMilliseconds,
    double EditorOverlayPassCpuMilliseconds,
    double RenderSubmissionCpuMilliseconds,
    int DynamicBufferOrphanCount,
    long DynamicBufferOrphanedBytes,
    double VoidPassCpuMilliseconds,
    double FloorPassCpuMilliseconds,
    double GridPassCpuMilliseconds,
    double ChunkPassCpuMilliseconds);

/// <summary>
/// Renderer contract shared by graphics APIs. World editing, chunk generation,
/// selection and camera state remain owned by the C# application layer.
/// Implementations own API-specific GPU resources and upload/draw operations.
/// </summary>
internal interface IVoxelRenderBackend : IDisposable
{
    string ApiName { get; }
    string GpuVendor { get; }
    string GpuRenderer { get; }
    string GraphicsApiVersion { get; }
    string GraphicsCapabilitiesSummary { get; }
    int MaximumTextureSize { get; }
    int MaximumSamples { get; }
    int MaximumRenderbufferSize { get; }
    int MaximumVertexAttributes { get; }
    int OpenGlMajorVersion { get; }
    int OpenGlMinorVersion { get; }
    int ActiveSamples { get; }
    string ShadingLanguageVersion { get; }
    bool IsCoreProfile { get; }
    bool IsSoftwareRenderer { get; }
    bool SupportsRequiredOpenGl { get; }
    bool GpuTimerQueriesSupported { get; }
    bool GpuTimerQueriesInitialized { get; }
    long GridPreparationRequestCount { get; }
    long GridBufferUploadCount { get; }
    long PresentationFramebufferQueryCount { get; }
    bool HasPendingUploads { get; }
    double? GetSkyTime();
    double? GetSkyTimeSpeed();
    void SetSkyTime(double normalizedTime);
    void SetSkyTimeSpeed(double multiplier);
    bool IsInitializationPending { get; }
    int PendingChunkUploadCount { get; }
    long PendingChunkUploadBytes { get; }
    int ResidentChunkMeshCount { get; }
    long ResidentChunkVertexCount { get; }
    long ResidentChunkIndexCount { get; }
    long ResidentChunkVertexBufferBytes { get; }
    long ResidentChunkIndexBufferBytes { get; }
    long SharedChunkVertexBufferCapacityBytes { get; }
    long SharedChunkIndexBufferCapacityBytes { get; }
    int LastChunkCandidateCount { get; }
    int LastChunkResidentTestCount { get; }
    int LastChunkDrawSubmissionCount { get; }
    int LastChunkFrustumCulledCount { get; }
    int LastChunkRenderDistanceCulledCount { get; }
    int LastChunkCaveCulledCount { get; }
    int LastFarFallbackChunkCount { get; }
    int LastFarFallbackMissingChunkCount { get; }
    int LastFarLod1RegionCount { get; }
    int LastFarLod2RegionCount { get; }
    int LastFarLod3RegionCount { get; }
    int LastFarTransitionRegionCount { get; }
    int PendingFarRegionBuildCount { get; }
    int PendingFarRegionUploadCount { get; }
    int AtlasUploadFailureCount { get; }
    long ChunkUploadRefusalCount { get; }
    long FarUploadRefusalCount { get; }
    long GpuEvictedChunkCount { get; }
    long GpuEvictedRegionCount { get; }
    string LastGpuShortage { get; }
    long LastRejectedUploadBytes { get; }
    long LastRayVoxelInstanceCount { get; }
    int LastRayVoxelBatchCount { get; }
    long LastRayVoxelProxyVertexCount { get; }
    int RayVoxelGpuChunkCount { get; }
    int RayVoxelGpuShapeCount { get; }
    long RayVoxelGpuTextureBytes { get; }
    event Action? RenderWorkReady;
    /// <summary>Raised by any call that changes what the next frame shows.</summary>
    event Action? Invalidated;
    /// <summary>
    /// GPU memory ran short: these chunks were dropped (or never taken) and
    /// <see cref="MemoryBudget.GpuRadiusCap"/> is the given radius. They must be
    /// forgotten so that they are built again once they are in range.
    /// </summary>
    event Action<int, IReadOnlyList<(int X, int Y, int Z)>>? ViewDistanceLowered;
    int LastFarRegionDrawCount { get; }
    bool HasLiveParticles { get; }
    long VideoMemoryBytes { get; }
    RenderFrameMetrics LastFrameMetrics { get; }

    void SetChunkMesh(int chunkX, int chunkY, int chunkZ, IndexedChunkMesh mesh);
    void SetOverlayLines(float[] vertices);
    void SetPreviewSurfaces(float[] vertices);
    void SetSelectionFill(float[] vertices);
    void CancelPendingChunkUpload(int chunkX, int chunkY, int chunkZ);
    void RemoveChunk(int chunkX, int chunkY, int chunkZ);
    void ClearChunks();
    void SetTextureAtlas(IReadOnlyList<byte[]> layers, Action<bool>? completed = null);
    /// <summary>GL_MAX_ARRAY_TEXTURE_LAYERS; 0 until the context has been queried.</summary>
    int MaximumArrayTextureLayers { get; }
    void SetParticles(IReadOnlyList<ParticleInstance> particles, int? particleCount = null);
    void Render(in RenderFrameSnapshot frame);
    void NotifyViewportResized();
    void ReleaseGraphicsResourcesOnContextThread();
}
