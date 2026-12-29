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
        float renderScale = Math.Clamp(frame.RenderScale, 0.35f, MemoryBudget.MaxRenderScale);
        _uploadTimeCapMilliseconds = frame.UploadMilliseconds;
        RenderQualitySettings quality = frame.Quality;
        RenderOptimizationSettings optimizations = frame.Optimizations;
        bool collectDiagnostics = frame.CollectDiagnostics;
        // Automatic motion resolution asks for GPU timing without the other diagnostics.
        bool collectGpuDiagnostics = frame.CollectGpuDiagnostics;
        long frameStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long previousFrameTimestamp = Interlocked.Exchange(ref _lastRenderCallbackTimestamp, frameStart);
        // A frame after an idle wait has no meaningful callback interval.
        long frameIntervalTicks = previousFrameTimestamp > 0 && !frame.AfterIdle ? frameStart - previousFrameTimestamp : 0;
        double measuredFrameIntervalMilliseconds = frameIntervalTicks > 0 &&
            frameIntervalTicks <= (long)(1.5 * System.Diagnostics.Stopwatch.Frequency)
            ? frameIntervalTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency
            : 0;
        long allocationStart = collectDiagnostics ? GC.GetAllocatedBytesForCurrentThread() : 0;
        _lastChunkDrawCalls = 0;
        _lastTotalDrawCalls = 0;
        Interlocked.Exchange(ref _lastRayVoxelInstanceCount, 0);
        Volatile.Write(ref _lastRayVoxelBatchCount, 0);
        Volatile.Write(ref _lastFarRegionDrawCount, 0);
        Interlocked.Exchange(ref _lastRayVoxelProxyVertexCount, 0);
        _lastUploadedBytes = 0;
        _lastBufferOrphanCount = 0;
        _lastBufferOrphanedBytes = 0;
        _lastGridBuildMilliseconds = 0;
        if (!_initialized)
        {
            GL.Viewport(0, 0, pixelWidth, pixelHeight);
            GL.ClearColor(0.018f, 0.028f, 0.045f, 1f);
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            if (!EnsureInitialized()) return;
        }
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
        _frameUploads = 0;
        _frameUploadMilliseconds = 0;
        if (Volatile.Read(ref _pendingGpuWork) != 0)
        {
            bool hasProcessableCommands;
            lock (_commandSync)
                hasProcessableCommands = HasProcessableGpuCommands_NoLock(processChunkUploads);

            if (hasProcessableCommands)
            {
                long uploadStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                ProcessPendingUploads(GetChunkUploadBudget(), GetChunkUploadByteBudget(), processChunkUploads,
                    frame.StreamCenter);
                if (collectDiagnostics)
                    uploadCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - uploadStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
        }
        if (processChunkUploads) ProcessFarChunkBuilds(frame.StreamCenter);
        MemoryBudget.NoteGpuVertexUse(_chunkVertexBufferCapacityBytes, _chunkVertexRanges.Used, _chunks.Count);
        MemoryBudget.GpuSlots = SlotUses();
        ApplyAtlasTextureFiltering(optimizations.NearestBlockTextures, optimizations.SmoothFarTextures);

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
        int samples = _multisampleUnavailable ? 0 : Math.Clamp(frame.Samples, 0, Math.Max(0, MaximumSamples));
        if (samples < 2) samples = 0;
        bool renderScaled = renderScale < 0.999f;
        bool offscreen = renderScaled || samples > 0;
        // Anti-aliasing was switched off: give its memory back.
        if (samples == 0 && _multisampleFramebuffer != 0) DeleteScaledFramebufferResources();
        if (offscreen)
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
                // Allocated once at full size; reduced scales draw into a corner of it.
                framebufferReady = EnsureScaledFramebuffer(pixelWidth, pixelHeight, samples);
            }
            catch
            {
                _scaledFramebufferUnavailable = true;
                try { DeleteScaledFramebufferResources(); } catch { }
            }

            if (framebufferReady)
            {
                GL.BindFramebuffer(FramebufferTarget.Framebuffer,
                    _multisampleFramebuffer != 0 ? _multisampleFramebuffer : _scaledFramebuffer);
            }
            else
            {
                offscreen = renderScaled = false;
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
            Vector3 haze = HazeColors().Horizon;
            GL.ClearColor(haze.X, haze.Y, haze.Z, 1.0f);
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
                GL.Enable(EnableCap.CullFace);
                GL.CullFace(TriangleFace.Back);
                // A slow frame cuts only what is drawn (haze follows); the grid keeps its size.
                double chunkDistance = renderDistance, chunkHeight = verticalRenderDistance;
                if (frame.DistanceCap > 0)
                {
                    chunkDistance = Math.Min(chunkDistance, frame.DistanceCap);
                    chunkHeight = Math.Min(chunkHeight, Math.Max(frame.DistanceCap,
                        Math.Abs(camera.Position.Y - frame.StreamCenter.Y) + DrawDistanceController.MinimumBlocks));
                }
                DrawChunks(camera, view, projection, chunkDistance, chunkHeight, aspect,
                    renderWidth, renderHeight, optimizations, frame.FarDistance);
                GL.Disable(EnableCap.CullFace);
                if (collectDiagnostics)
                    chunkPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - passStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            else
            {
                PublishChunkSubmissionMetrics(_residentChunks.Count, 0, 0);
            }

            if (skybox is not null)
            {
                skybox.Draw(camera, renderWidth, renderHeight, optimizations.AtmosphericFade && !camera.Orthographic);
                _lastTotalDrawCalls++;
            }
            if (skyPassStart != 0)
                skyPassCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - skyPassStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            // Transparent world backdrops and editor guides are layered after
            // the sky; depth testing still keeps them behind nearer solid blocks.
            // The lower sky already is the void colour.
            if (skybox is null && quality.DrawVoidPass && _voidVertexCount > 0)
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

            if (offscreen)
            {
                long presentStart = collectDiagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                // "Sharp upscale" keeps hard pixels; without it a smaller picture is smoothed.
                PresentScaledFrame(presentationFramebuffer, renderWidth, renderHeight, pixelWidth, pixelHeight,
                    linear: renderScaled && !optimizations.PixelCrispUpscaling, sharpen: false);
                if (collectDiagnostics)
                    presentCpuMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - presentStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            if (frame.ShowCrosshair)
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
