using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private bool EnsureInitialized()
    {
        if (_initialized) return true;
        switch (_initializationStage)
        {
            case 0:
                InitializeGraphicsCapabilities();
                break;
            case 1:
                // Unified ray-DDA chunks carry no indexed voxel triangles.
                // Keep the legacy shaders available for rollback, but do not
                // compile them on the active renderer startup path.
                if (!VoxelRenderingMode.UseUnifiedHierarchicalRayVoxelRendering)
                {
                    _blockProgram = CreateProgram("block surface", BlockVertexShader, BlockFragmentShader);
                    _blockOpaqueProgram = CreateProgram("opaque block surface", BlockVertexShader, BlockOpaqueFragmentShader);
                }
                break;
            case 2:
                if (!Demo7EngineMode.Active)
                    _lineProgram = CreateProgram("line overlay", LineVertexShader, LineFragmentShader);
                break;
            case 3:
                if (!Demo7EngineMode.Active)
                    _particleProgram = CreateProgram("particle", ParticleVertexShader, ParticleFragmentShader);
                break;
            case 4:
                if (!Demo7EngineMode.Active)
                    _overlayProgram = CreateProgram("editor overlay", OverlayVertexShader, OverlayFragmentShader);
                break;
            case 5:
                if (!Demo7EngineMode.Active)
                    _presentProgram = CreateProgram("scaled-frame presentation", PresentVertexShader, PresentFragmentShader);
                break;
            case 6:
                if (!Demo7EngineMode.Active)
                {
                    var skybox = new SkyboxMesh();
                    lock (_skyTimeSync)
                    {
                        _skyboxMesh = skybox;
                        if (_pendingSkyTime is double savedTime) skybox.SetTime(savedTime);
                        if (_pendingSkyTimeSpeed is double savedSpeed) skybox.SetTimeSpeed(savedSpeed);
                    }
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
        // Demo 7 owns its own full-screen ray program, world textures and VAO.
        // Do not allocate legacy mesh, grid, particle or overlay resources.
        if (Demo7EngineMode.Active) return;

        _presentTextureLoc = GL.GetUniformLocation(_presentProgram, "uSource");
        _presentVao = GL.GenVertexArray();
        _crosshairVao = GL.GenVertexArray();
        _crosshairVbo = GL.GenBuffer();
        _crosshairVertexCount = UploadPositionBuffer(_crosshairVao, _crosshairVbo, BuildCrosshairVertices());
        _gridColorVao = GL.GenVertexArray();
        _gridColorVbo = GL.GenBuffer();
        InitializeColorBuffer(_gridColorVao, _gridColorVbo);
        if (!VoxelRenderingMode.UseUnifiedHierarchicalRayVoxelRendering)
        {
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
        }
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
        // Demo 7 owns the active world shader and texture set; do not initialize the retired per-block proxy ray renderer.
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

    private bool HasPendingGpuCommands_NoLock() =>
        _atlasUploadPending || _clearChunksPending || _pendingChunkUploads.Count > 0 ||
        _pendingRayVoxelUploads.Count > 0 || _pendingChunkRemovals.Count > 0 ||
        _overlayLinesPending || _previewSurfacesPending || _selectionFillPending;

    private bool HasProcessableGpuCommands_NoLock(bool includeChunkUploads) =>
        _atlasUploadPending || _clearChunksPending || _pendingChunkRemovals.Count > 0 ||
        (includeChunkUploads && (_pendingChunkUploads.Count > 0 || _pendingRayVoxelUploads.Count > 0)) ||
        _overlayLinesPending || _previewSurfacesPending || _selectionFillPending;

}
