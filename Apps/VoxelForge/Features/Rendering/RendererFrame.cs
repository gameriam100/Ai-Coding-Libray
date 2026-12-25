using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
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
        float renderScale = Demo7EngineMode.Active ? 1.0f : Math.Clamp(frame.RenderScale, 0.5f, MemoryBudget.MaxRenderScale);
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
        Interlocked.Exchange(ref _lastRayVoxelInstanceCount, 0);
        Volatile.Write(ref _lastRayVoxelBatchCount, 0);
        Interlocked.Exchange(ref _lastRayVoxelProxyVertexCount, 0);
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
        bool processChunkUploads = !Demo7EngineMode.Active && quality.DrawChunkPass;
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
        if (!Demo7EngineMode.Active) ApplyAtlasTextureFiltering(optimizations.NearestBlockTextures);

        // The common editor frame has no particles. Avoid entering the shared command
        // lock and copying an empty particle array on those frames.
        if (!Demo7EngineMode.Active && quality.DrawParticlePass && Volatile.Read(ref _particleInstanceCount) > 0)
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
        if (!Demo7EngineMode.Active) RequestGridPreparation(frame.GridAnchor.X, frame.GridAnchor.Y,
            renderDistance, quality.GridDetail, quality.ShowGrid && quality.DrawGridPass,
            quality.DrawFloorPass, quality.DrawVoidPass, optimizations.CacheGridRegions);
        long gridUploadStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (!Demo7EngineMode.Active) ProcessPendingGridPreparation();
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

        // native OpenTK renderer and other render passes may leave framebuffer state behind.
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
            if (Demo7EngineMode.Active)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawDemo7World(camera, renderWidth, renderHeight, renderDistance);
                if (collectDiagnostics)
                    chunkPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            else if (quality.DrawChunkPass && _chunks.Count > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                GL.Enable(EnableCap.CullFace);
                GL.CullFace(TriangleFace.Back);
                DrawChunks(camera, view, projection, renderDistance, verticalRenderDistance, aspect,
                    renderWidth, renderHeight, optimizations.MicrovoxelLod);
                GL.Disable(EnableCap.CullFace);
                if (collectDiagnostics)
                    chunkPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            else
            {
                PublishChunkSubmissionMetrics(_residentChunks.Count, 0, 0);
            }

            if (!Demo7EngineMode.Active && skybox is not null)
            {
                skybox.Draw(camera, renderWidth, renderHeight, quality.DrawVoidPass);
                _lastTotalDrawCalls++;
            }
            if (skyPassStart != 0)
                skyPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - skyPassStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            // Transparent world backdrops and editor guides are layered after
            // the sky; depth testing still keeps them behind nearer solid blocks.
            if (!Demo7EngineMode.Active && quality.DrawVoidPass && _voidVertexCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawVoid(view, projection);
                if (collectDiagnostics)
                    voidPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            if (!Demo7EngineMode.Active && quality.DrawFloorPass && _floorVertexCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawFloor(view, projection);
                if (collectDiagnostics)
                    floorPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            if (!Demo7EngineMode.Active && quality.DrawGridPass && _gridColorVertexCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawGrid(view, projection, quality.ShowGrid, camera.Position, renderDistance);
                if (collectDiagnostics)
                    gridPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }

            if (!Demo7EngineMode.Active && quality.DrawParticlePass && _particleFrameCount > 0)
            {
                long passStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                DrawParticles(camera, view, projection, renderDistance, verticalRenderDistance);
                if (collectDiagnostics)
                    particlePassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }

            if (!Demo7EngineMode.Active && quality.DrawEditorOverlays)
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
            if (frame.ShowCrosshair && !Demo7EngineMode.Active)
                DrawCrosshair(pixelWidth, pixelHeight);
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

}
