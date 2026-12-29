using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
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
            // The 2D view looks from far outside the loaded area: distance limits and
            // haze measured from its eye would remove everything.
            _horizontalRenderLimit = camera.Orthographic ? float.MaxValue
                : Math.Max((float)horizontalRenderDistance, camera.NearPlane);
            _verticalRenderLimit = camera.Orthographic ? float.MaxValue : (float)verticalRenderDistance;
        }

        public bool IntersectsRenderDistance(Vector3 center, float radius)
        {
            Vector3 delta = center - _position;
            return ChunkViewCullingPolicy.IntersectsRenderDistance(
                delta.X, delta.Y, delta.Z, _horizontalRenderLimit, _verticalRenderLimit, radius);
        }

        public bool IntersectsViewFrustum(Vector3 center, float radius)
        {
            Vector3 delta = center - _position;
            return ChunkViewCullingPolicy.IntersectsViewFrustum(
                Vector3.Dot(delta, _forward),
                MathF.Abs(Vector3.Dot(delta, _right)),
                MathF.Abs(Vector3.Dot(delta, _up)),
                _orthographic, _halfWidth, _halfHeight, _horizontalTan, _verticalTan,
                _horizontalPlaneRadiusScale, _verticalPlaneRadiusScale,
                _nearPlane, _farPlane, radius);
        }

        public bool IntersectsSphere(Vector3 center, float radius) =>
            IntersectsRenderDistance(center, radius) && IntersectsViewFrustum(center, radius);
    }

    private readonly record struct HazeLocations(int Horizon, int Upper, int Zenith, int Fog, int Dots, int Cap)
    {
        public static HazeLocations Of(int program) => new(
            GL.GetUniformLocation(program, "uHazeHorizon"), GL.GetUniformLocation(program, "uHazeUpper"),
            GL.GetUniformLocation(program, "uHazeZenith"), GL.GetUniformLocation(program, "uFog"),
            GL.GetUniformLocation(program, "uDots"), GL.GetUniformLocation(program, "uHazeCap"));
    }

    private readonly record struct BlockUniforms(int Mvp, int Translation, int Sun, int Ambient, int Direct,
        int SunColor, int Camera, int Atlas, int Light, int LightSlots, int LightTexel, int Fade, HazeLocations Haze)
    {
        public static BlockUniforms Of(int program)
        {
            int At(string name) => GL.GetUniformLocation(program, name);
            return new(At("uModelViewProjection"), At("uRegionTranslation"), At("uSunDirection"),
                At("uAmbientIntensity"), At("uDirectIntensity"), At("uSunColor"), At("uCameraPosition"),
                At("uAtlas"), At("uLight"), At("uLightSlots[0]"), At("uLightTexel"), At("uFade"),
                HazeLocations.Of(program));
        }
    }

    // How strong the haze may get at the render distance when the dots finish the fade.
    private const float HazeUnderDots = 0.45f;
    private Vector4 _dotRange;
    private float _hazeCap = 1f;
    private readonly List<RenderRegionEntry> _dottedRegions = new();
    private readonly List<ChunkSubmissionRange> _unbatchedSubmissionRanges = new();
    private int[] _farMultiDrawCounts = Array.Empty<int>();
    private IntPtr[] _farMultiDrawOffsets = Array.Empty<IntPtr>();
    private int[] _farMultiDrawBaseVertices = Array.Empty<int>();

    private (Vector3 Horizon, Vector3 Upper, Vector3 Zenith) HazeColors() =>
        _skyboxMesh?.GetHazeColors() ??
        (new Vector3(0.70f, 0.81f, 0.89f), new Vector3(0.47f, 0.73f, 0.96f), new Vector3(0.18f, 0.50f, 0.92f));

    private void SetHazeUniforms(in HazeLocations locations, Vector4 fog)
    {
        var haze = HazeColors();
        GL.Uniform3(locations.Horizon, haze.Horizon);
        GL.Uniform3(locations.Upper, haze.Upper);
        GL.Uniform3(locations.Zenith, haze.Zenith);
        GL.Uniform4(locations.Fog, fog);
        GL.Uniform4(locations.Dots, _dotRange);
        GL.Uniform1(locations.Cap, _hazeCap);
    }

    private void DrawChunks(RenderCameraState camera, Matrix4 view, Matrix4 projection,
        double renderDistance, double verticalRenderDistance, float aspect,
        int renderWidth, int renderHeight, in RenderOptimizationSettings optimizations, float farDistance)
    {
        var residentChunks = _residentChunks;
        int residentChunkCount = residentChunks.Count;
        // Ray-only chunks intentionally do not allocate the legacy triangle VAO.
        // Do not return here: their DDA instances are submitted below.
        bool regionBatching = RegionBatchingEnabled;
        if (residentChunkCount == 0 || (regionBatching && _residentRegions.Count == 0))
        {
            PublishChunkSubmissionMetrics(residentChunkCount, 0, 0);
            PublishChunkVisibilityDiagnostics(0, 0, 0, 0, 0, 0, 0, 0, 0);
            return;
        }

        if (_multiDrawCounts.Length < residentChunkCount)
        {
            _multiDrawCounts = new int[residentChunkCount];
            _multiDrawOffsets = new IntPtr[residentChunkCount];
            _multiDrawBaseVertices = new int[residentChunkCount];
        }
        if (_farMultiDrawCounts.Length < residentChunkCount)
        {
            _farMultiDrawCounts = new int[residentChunkCount];
            _farMultiDrawOffsets = new IntPtr[residentChunkCount];
            _farMultiDrawBaseVertices = new int[residentChunkCount];
        }

        _regionSortCameraPosition = camera.Position;
        _frontToBackRegions.Clear();
        if (regionBatching)
        {
            _frontToBackRegions.AddRange(_residentRegions);
        }
        else
        {
            ChunkSubmissionBatchPolicy.FillUnbatched(residentChunkCount, _unbatchedSubmissionRanges);
            foreach (ChunkSubmissionRange range in _unbatchedSubmissionRanges)
            {
                RenderChunkEntry chunk = residentChunks[range.FirstChunkIndex];
                _frontToBackRegions.Add(new RenderRegionEntry(
                    chunk.Region, chunk.RegionModel, range.FirstChunkIndex, range.ChunkCount));
            }
        }
        if (regionBatching && FrontToBackRegionSortingEnabled)
            _frontToBackRegions.Sort(_frontToBackRegionComparer);
        UpdateCaveVisibility(camera, renderDistance, verticalRenderDistance);

        Vector3 forward = camera.Forward.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Forward) : -Vector3.UnitZ;
        Vector3 upHint = camera.Up.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Up) : Vector3.UnitY;
        Vector3 right = Vector3.Cross(forward, upHint);
        if (right.LengthSquared < 1e-8f) right = Vector3.UnitX;
        else right = Vector3.Normalize(right);
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));
        // Frustum parameters are calculated once, then reused for every region and chunk.
        RenderFrustum frustum = new(camera, forward, right, up, aspect,
            renderDistance, verticalRenderDistance);

        var skyLighting = _skyboxMesh?.GetLightingState() ??
            (new Vector3(-0.42f, 0.86f, -0.30f), 0.78f, 0.22f, Vector3.One);
        float horizontalEnd = Math.Max(1f, (float)renderDistance);
        float verticalEnd = Math.Max(1f, (float)verticalRenderDistance);
        var never = new Vector4(1e9f, 2e9f, 1e9f, 2e9f);
        // Haze only with "Far fade" on: otherwise the dots alone end the view, as in 1.6.
        var fog = optimizations.AtmosphericFade && !camera.Orthographic
            ? new Vector4(horizontalEnd * 0.45f, horizontalEnd, verticalEnd * 0.75f, verticalEnd) : never;
        bool edgeDots = optimizations.EdgeDots && !camera.Orthographic;
        _dotRange = edgeDots ? new Vector4(Math.Max(0f, horizontalEnd - ChunkEdgeFadeWidth), horizontalEnd,
            Math.Max(0f, verticalEnd - ChunkEdgeFadeWidth), verticalEnd) : never;
        _hazeCap = edgeDots ? HazeUnderDots : 1f;
        Matrix4 viewProjection = view * projection;

        GL.ActiveTexture(TextureUnit.Texture2);
        GL.BindTexture(TextureTarget.Texture3D, _light.Texture);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
        GL.Disable(EnableCap.Blend);
        GL.DepthMask(true);
        GL.BindVertexArray(_chunkVao);

        void UseBlockProgram(int program, in BlockUniforms u)
        {
            GL.UseProgram(program);
            GL.Uniform3(u.Sun, skyLighting.Item1.X, skyLighting.Item1.Y, skyLighting.Item1.Z);
            GL.Uniform1(u.Ambient, skyLighting.Item2);
            GL.Uniform1(u.Direct, skyLighting.Item3);
            GL.Uniform3(u.SunColor, skyLighting.Item4.X, skyLighting.Item4.Y, skyLighting.Item4.Z);
            GL.Uniform3(u.Camera, camera.Position.X, camera.Position.Y, camera.Position.Z);
            GL.Uniform1(u.Atlas, 0);
            GL.Uniform1(u.Light, 2);
            GL.Uniform3(u.LightTexel, 1f / _light.Width, 1f / _light.Height, 1f / _light.Depth);
            SetHazeUniforms(u.Haze, fog);
        }

        int visibleChunkCount = 0;
        int drawSubmissionCount = 0;
        void Count((int VisibleChunks, int DrawCalls) result)
        {
            if (result.VisibleChunks == 0) return;
            visibleChunkCount += result.VisibleChunks;
            drawSubmissionCount += result.DrawCalls;
            _lastChunkDrawCalls += result.DrawCalls;
            _lastTotalDrawCalls += result.DrawCalls;
        }

        _farDrawnChunks.Clear();
        _rayFadeChunks.Clear();
        _dottedRegions.Clear();
        double now = System.Diagnostics.Stopwatch.GetElapsedTime(0).TotalMilliseconds;
        bool swapping = false;
        int frustumCulled = 0, renderDistanceCulled = 0, caveCulled = 0;
        int farFallbackChunks = 0, farFallbackMissingChunks = 0;
        int farLod1 = 0, farLod2 = 0, farLod3 = 0, farTransitions = 0;
        FarLodPressure pressure = MemoryBudget.Pressure switch
        {
            MemoryPressure.Critical => FarLodPressure.Critical,
            MemoryPressure.High => FarLodPressure.High,
            _ => FarLodPressure.Normal
        };
        float chunkFarSwitchDistance = RegionLod.AdaptiveSwitchDistance(farDistance,
            pressure, MemoryBudget.GpuVertexUsedBytes, MemoryBudget.GpuVertexCapacityBytes);
        UseBlockProgram(_blockProgram, _blockSolid);
        foreach (RenderRegionEntry regionEntry in _frontToBackRegions)
        {
            if (regionBatching && !IsRegionDrawable(regionEntry.Region, frustum, out bool regionDistanceRejected))
            {
                if (regionDistanceRejected) renderDistanceCulled += regionEntry.ChunkCount;
                else frustumCulled += regionEntry.ChunkCount;
                continue;
            }
            if (!HasDrawableChunk(regionEntry, residentChunks, frustum,
                out int regionFrustumCulled, out int regionDistanceChunkCulled, out int regionCaveCulled))
            {
                frustumCulled += regionFrustumCulled;
                renderDistanceCulled += regionDistanceChunkCulled;
                caveCulled += regionCaveCulled;
                continue;
            }
            frustumCulled += regionFrustumCulled;
            renderDistanceCulled += regionDistanceChunkCulled;
            caveCulled += regionCaveCulled;
            GraphicsRegionKey region = regionEntry.Region;
            bool regionTransition = false;
            for (int i = 0; i < regionEntry.ChunkCount; i++)
            {
                RenderChunkEntry chunk = residentChunks[regionEntry.FirstChunkIndex + i];
                var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ);
                FarChunkLod? state = UpdateFarChunk(key, camera.Position,
                    _rayChunks.ContainsKey(key) ? chunkFarSwitchDistance * RayFarSwitchScale : chunkFarSwitchDistance,
                    chunk.Mesh.FarOnly, now);
                if (state is not null)
                {
                    if (state.Swap.Swapping)
                    {
                        farTransitions++;
                        regionTransition = true;
                    }
                    else
                    {
                        switch (state.Swap.Level)
                        {
                            case 1: farLod1++; break;
                            case 2: farLod2++; break;
                            case 3: farLod3++; break;
                        }
                    }
                }
                if (!chunk.Mesh.FarOnly) continue;
                if (chunk.Mesh.IndexCount > 0) farFallbackChunks++;
                else if (state is null || state.Swap.Level == 0) farFallbackMissingChunks++;
            }

            swapping |= regionTransition;
            // Only the presentation pass is grouped by region. Mesh ownership and LOD
            // decisions are per chunk, even when adjacent chunks are in the same region.
            if (regionTransition || (edgeDots && RegionLod.TouchesEdge(camera.Position.X,
                camera.Position.Y, camera.Position.Z, region.X, region.Y, region.Z, _dotRange.X, _dotRange.Z)))
            {
                _dottedRegions.Add(regionEntry);
                continue;
            }
            Count(DrawChunkRegion(regionEntry, _blockSolid, residentChunks, frustum, viewProjection, now));
        }
        if (_dottedRegions.Count > 0)
        {
            UseBlockProgram(_blockDotsProgram, _blockDots);
            foreach (RenderRegionEntry regionEntry in _dottedRegions)
                Count(DrawChunkRegion(regionEntry, _blockDots, residentChunks, frustum, viewProjection, now));
        }
        // A level swap is running: ask for the next frame.
        if (swapping) Invalidated?.Invoke();

        float pixelScale = camera.Orthographic ? camera.OrthographicWidth / renderWidth
            : 2f * MathF.Tan(camera.FieldOfViewRadians * 0.5f) / renderWidth;
        (int rayDrawCalls, int rayChunkCount) = DrawRayChunks(viewProjection, camera, frustum, residentChunks,
            fog, forward, right * pixelScale, up * pixelScale,
            skyLighting.Item1, skyLighting.Item2, skyLighting.Item3, skyLighting.Item4);
        PublishChunkSubmissionMetrics(residentChunkCount,
            visibleChunkCount + rayChunkCount, drawSubmissionCount + rayDrawCalls);
        PublishChunkVisibilityDiagnostics(frustumCulled, renderDistanceCulled, caveCulled,
            farFallbackChunks, farFallbackMissingChunks, farLod1, farLod2, farLod3, farTransitions);
        ChunkLifecycleRecorder.RecordFrameIfDue(
            residentChunkCount, visibleChunkCount + rayChunkCount,
            frustumCulled, renderDistanceCulled, caveCulled, farFallbackMissingChunks);
        GL.BindVertexArray(0);
    }

    private void PublishChunkVisibilityDiagnostics(int frustumCulled, int renderDistanceCulled,
        int caveCulled, int farFallbackChunks, int farFallbackMissingChunks, int farLod1,
        int farLod2, int farLod3, int farTransitions)
    {
        Volatile.Write(ref _lastChunkFrustumCulledCount, frustumCulled);
        Volatile.Write(ref _lastChunkRenderDistanceCulledCount, renderDistanceCulled);
        Volatile.Write(ref _lastChunkCaveCulledCount, caveCulled);
        Volatile.Write(ref _lastFarFallbackChunkCount, farFallbackChunks);
        Volatile.Write(ref _lastFarFallbackMissingChunkCount, farFallbackMissingChunks);
        Volatile.Write(ref _lastFarLod1RegionCount, farLod1);
        Volatile.Write(ref _lastFarLod2RegionCount, farLod2);
        Volatile.Write(ref _lastFarLod3RegionCount, farLod3);
        Volatile.Write(ref _lastFarTransitionRegionCount, farTransitions);
    }

    private enum ChunkCullReason : byte
    {
        Drawable,
        RenderDistance,
        Frustum,
        Cave
    }

    private ChunkCullReason GetChunkCullReason(in RenderChunkEntry chunk, in RenderFrustum frustum,
        bool includeCaveCulling = true)
    {
        Vector3 center = new(chunk.ChunkX * 16f + 8f, chunk.ChunkY * 16f + 8f,
            chunk.ChunkZ * 16f + 8f);
        if (RenderDistanceCulling && !frustum.IntersectsRenderDistance(center, 13.8565f))
            return ChunkCullReason.RenderDistance;
        if (FrustumCulling && !frustum.IntersectsViewFrustum(center, 13.8565f))
            return ChunkCullReason.Frustum;
        if (includeCaveCulling && CaveCulling &&
            !_visibility.IsVisible(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ))
            return ChunkCullReason.Cave;
        return ChunkCullReason.Drawable;
    }

    private bool IsChunkDrawable(in RenderChunkEntry chunk, in RenderFrustum frustum) =>
        GetChunkCullReason(chunk, frustum) == ChunkCullReason.Drawable;

    private static bool IsRegionDrawable(GraphicsRegionKey region, RenderFrustum frustum,
        out bool renderDistanceRejected)
    {
        renderDistanceRejected = false;
        if (!RegionBatchingEnabled || !RegionFrustumCulling ||
            (!FrustumCulling && !RenderDistanceCulling))
            return true;

        const float regionBoundingRadius = 27.713f;
        Vector3 center = new(region.X * 32f + 16f, region.Y * 32f + 16f, region.Z * 32f + 16f);
        if (RenderDistanceCulling && !frustum.IntersectsRenderDistance(center, regionBoundingRadius))
        {
            renderDistanceRejected = true;
            return false;
        }
        return !FrustumCulling || frustum.IntersectsViewFrustum(center, regionBoundingRadius);
    }

    private bool HasDrawableChunk(RenderRegionEntry regionEntry, List<RenderChunkEntry> residentChunks,
        in RenderFrustum frustum, out int frustumCulled, out int renderDistanceCulled, out int caveCulled)
    {
        frustumCulled = 0;
        renderDistanceCulled = 0;
        caveCulled = 0;
        if (!ResidentRegionRangeRules.IsValid(
            regionEntry.FirstChunkIndex,
            regionEntry.ChunkCount,
            residentChunks,
            regionEntry.Region,
            static chunk => chunk.Region))
        {
            ChunkLifecycleRecorder.RecordOnce("region-range-invalid",
                (regionEntry.Region.X, regionEntry.Region.Y, regionEntry.Region.Z),
                regionEntry.FirstChunkIndex, regionEntry.ChunkCount,
                $"residentChunks={residentChunks.Count}; batching={RegionBatchingEnabled}");
            return false;
        }

        bool anyDrawable = false;
        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunk = residentChunks[regionEntry.FirstChunkIndex + i];
            var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ);
            switch (GetChunkCullReason(chunk, frustum))
            {
                case ChunkCullReason.Frustum:
                    ChunkLifecycleRecorder.RecordOnce("culled-frustum", key);
                    frustumCulled++;
                    break;
                case ChunkCullReason.RenderDistance:
                    ChunkLifecycleRecorder.RecordOnce("culled-render-distance", key);
                    renderDistanceCulled++;
                    break;
                case ChunkCullReason.Cave:
                    ChunkLifecycleRecorder.RecordOnce("culled-cave", key);
                    caveCulled++;
                    break;
                default:
                    anyDrawable = true;
                    break;
            }
        }
        return anyDrawable;
    }

    private static bool HasFarOnlyChunk(RenderRegionEntry regionEntry, List<RenderChunkEntry> residentChunks)
    {
        for (int i = 0; i < regionEntry.ChunkCount; i++)
            if (residentChunks[regionEntry.FirstChunkIndex + i].Mesh.FarOnly) return true;
        return false;
    }

    private const int FullSkyFlag = 0x40000000;
    private readonly int[] _farLightSlots = new int[8];

    private (int VisibleChunks, int DrawCalls) DrawChunkRegion(RenderRegionEntry regionEntry, in BlockUniforms uniforms,
        List<RenderChunkEntry> residentChunks, RenderFrustum frustum, Matrix4 viewProjection, double now)
    {
        int fullCount = 0, farCount = 0, visibleChunks = 0, drawCalls = 0;
        Array.Clear(_regionLightSlots);
        GraphicsRegionKey region = regionEntry.Region;
        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunk = residentChunks[regionEntry.FirstChunkIndex + i];
            int lightIndex = (chunk.ChunkX - region.X * 2) + 2 * (chunk.ChunkY - region.Y * 2) +
                4 * (chunk.ChunkZ - region.Z * 2);
            _regionLightSlots[lightIndex] = chunk.Mesh.LightSlot | (chunk.Mesh.FarOnly ? FullSkyFlag : 0);
        }
        for (int i = 0; i < _farLightSlots.Length; i++)
            _farLightSlots[i] = _regionLightSlots[i] | FullSkyFlag;

        Matrix4 modelViewProjection = regionEntry.RegionModel * viewProjection;
        GL.UniformMatrix4(uniforms.Mvp, true, ref modelViewProjection);
        GL.Uniform3(uniforms.Translation, region.X * (float)ChunkRegionSize,
            region.Y * (float)ChunkRegionSize, region.Z * (float)ChunkRegionSize);
        GL.Uniform1(uniforms.LightSlots, 8, _regionLightSlots);

        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunk = residentChunks[regionEntry.FirstChunkIndex + i];
            if (!IsChunkDrawable(chunk, frustum)) continue;
            var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ);
            ChunkLifecycleRecorder.RecordOnce("visible-candidate", key,
                chunk.Mesh.VertexCount, chunk.Mesh.IndexCount, $"far={chunk.Mesh.FarOnly}");
            _farChunkLods.TryGetValue(key, out FarChunkLod? state);
            if (state is null || (!state.Swap.Swapping && state.Swap.Level == 0))
            {
                if (chunk.Mesh.IndexCount > 0)
                {
                    _multiDrawCounts[fullCount] = chunk.Mesh.IndexCount;
                    _multiDrawOffsets[fullCount] = IntPtr.Zero;
                    _multiDrawBaseVertices[fullCount] = chunk.Mesh.BaseVertex;
                    fullCount++;
                    visibleChunks++;
                    ChunkLifecycleRecorder.RecordOnce("drawn-full", key,
                        chunk.Mesh.VertexCount, chunk.Mesh.IndexCount, $"baseVertex={chunk.Mesh.BaseVertex}");
                }
                else if (_rayChunks.TryGetValue(key, out RayChunkGpu? rayOnly))
                    ChunkLifecycleRecorder.RecordOnce("visible-ray-only", key,
                        rayOnly.Volume.Boxes.Length, rayOnly.Volume.Shapes.Length,
                        $"no triangle indices; ray cells={rayOnly.Volume.Cells.Length}");
                else
                    ChunkLifecycleRecorder.RecordOnce("visible-no-geometry", key,
                        chunk.Mesh.VertexCount, chunk.Mesh.IndexCount,
                        $"no triangle indices; farOnly={chunk.Mesh.FarOnly}");
                continue;
            }

            LevelSwap swap = state.Swap;
            if (swap.Swapping)
            {
                int step = swap.Step(now);
                int fromFade = RegionFade.Code(false, step);
                int toFade = RegionFade.Code(true, step);
                int fromDrawn = DrawFarChunkForm(chunk, state, swap.From, fromFade, uniforms);
                int toDrawn = DrawFarChunkForm(chunk, state, swap.Level, toFade, uniforms);
                if (fromDrawn > 0 || toDrawn > 0)
                {
                    visibleChunks++;
                    ChunkLifecycleRecorder.RecordOnce("drawn-transition", key,
                        chunk.Mesh.VertexCount, chunk.Mesh.IndexCount, $"from={swap.From}; to={swap.Level}");
                }
                else if (_rayChunks.TryGetValue(key, out RayChunkGpu? rayOnly))
                    ChunkLifecycleRecorder.RecordOnce("visible-ray-only-transition", key,
                        rayOnly.Volume.Boxes.Length, rayOnly.Volume.Shapes.Length,
                        $"from={swap.From}; to={swap.Level}");
                else
                    ChunkLifecycleRecorder.RecordOnce("visible-no-lod-geometry", key,
                        chunk.Mesh.VertexCount, chunk.Mesh.IndexCount, $"from={swap.From}; to={swap.Level}");
            }
            else if (swap.Level == 0)
            {
                if (chunk.Mesh.IndexCount > 0)
                {
                    _multiDrawCounts[fullCount] = chunk.Mesh.IndexCount;
                    _multiDrawOffsets[fullCount] = IntPtr.Zero;
                    _multiDrawBaseVertices[fullCount] = chunk.Mesh.BaseVertex;
                    fullCount++;
                    visibleChunks++;
                }
            }
            else
            {
                FarMesh mesh = state.At(swap.Level);
                if (mesh.VertexCount <= 0) continue;
                _farMultiDrawCounts[farCount] = mesh.VertexCount / 4 * 6;
                _farMultiDrawOffsets[farCount] = IntPtr.Zero;
                _farMultiDrawBaseVertices[farCount] = mesh.Offset / BytesPerVertex;
                farCount++;
                visibleChunks++;
                ChunkLifecycleRecorder.RecordOnce("drawn-far", key,
                    mesh.VertexCount, mesh.VertexCount / 4 * 6, $"level={swap.Level}; offset={mesh.Offset}");
                _farDrawnChunks.Add(key);
            }
        }

        if (fullCount > 0)
        {
            GL.Uniform1(uniforms.Fade, 0);
            if (MultiDrawSubmissionEnabled)
            {
                GL.MultiDrawElementsBaseVertex(PrimitiveType.Triangles, _multiDrawCounts,
                    DrawElementsType.UnsignedInt, _multiDrawOffsets, fullCount, _multiDrawBaseVertices);
                drawCalls++;
            }
            else
            {
                for (int i = 0; i < fullCount; i++)
                {
                    GL.DrawElementsBaseVertex(PrimitiveType.Triangles, _multiDrawCounts[i],
                        DrawElementsType.UnsignedInt, _multiDrawOffsets[i], _multiDrawBaseVertices[i]);
                    drawCalls++;
                }
            }
        }
        if (farCount > 0)
        {
            GL.Uniform1(uniforms.Fade, 0);
            GL.Uniform1(uniforms.LightSlots, 8, _farLightSlots);
            if (MultiDrawSubmissionEnabled)
            {
                GL.MultiDrawElementsBaseVertex(PrimitiveType.Triangles, _farMultiDrawCounts,
                    DrawElementsType.UnsignedInt, _farMultiDrawOffsets, farCount, _farMultiDrawBaseVertices);
                drawCalls++;
            }
            else
            {
                for (int i = 0; i < farCount; i++)
                {
                    GL.DrawElementsBaseVertex(PrimitiveType.Triangles, _farMultiDrawCounts[i],
                        DrawElementsType.UnsignedInt, _farMultiDrawOffsets[i], _farMultiDrawBaseVertices[i]);
                    drawCalls++;
                }
            }
            Interlocked.Add(ref _lastFarRegionDrawCount, farCount);
        }
        return (visibleChunks, drawCalls);
    }

    private int DrawFarChunkForm(RenderChunkEntry chunk, FarChunkLod state, int level, int fade,
        in BlockUniforms uniforms)
    {
        var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ);
        // A far-only draft with neither triangle nor ray fallback has no outgoing form
        // to cross-fade from. Show its first uploaded 3D mesh immediately instead of
        // dissolving from empty space and creating a temporary hole.
        if (level > 0 && state.Swap.Swapping && state.Swap.From == 0 &&
            chunk.Mesh.IndexCount == 0 && !_rayChunks.ContainsKey(key))
            fade = 0;
        GL.Uniform1(uniforms.Fade, fade);
        if (level == 0)
        {
            if (fade == 0) _rayFadeChunks.Remove(key);
            else _rayFadeChunks[key] = fade;
            if (chunk.Mesh.IndexCount <= 0) return 0;
            GL.DrawElementsBaseVertex(PrimitiveType.Triangles, chunk.Mesh.IndexCount,
                DrawElementsType.UnsignedInt, IntPtr.Zero, chunk.Mesh.BaseVertex);
            return 1;
        }

        // Ray content is faded with the full chunk only during transitions to/from LOD0.
        // Between far levels it is absent, and the chunk's own far mesh takes over.
        FarMesh mesh = state.At(level);
        // An empty far mesh must not hide the chunk's ray-traced blocks.
        if (mesh.VertexCount <= 0) return 0;
        if (!(state.Swap.Swapping && (state.Swap.From == 0 || state.Swap.Level == 0)))
            _farDrawnChunks.Add(key);
        GL.Uniform1(uniforms.LightSlots, 8, _farLightSlots);
        GL.DrawElementsBaseVertex(PrimitiveType.Triangles, mesh.VertexCount / 4 * 6,
            DrawElementsType.UnsignedInt, IntPtr.Zero, mesh.Offset / BytesPerVertex);
        GL.Uniform1(uniforms.LightSlots, 8, _regionLightSlots);
        Interlocked.Increment(ref _lastFarRegionDrawCount);
        return 1;
    }

    private void PublishChunkSubmissionMetrics(int candidates, int residentMeshes, int drawSubmissions)
    {
        Volatile.Write(ref _lastChunkCandidateCount, candidates);
        Volatile.Write(ref _lastChunkResidentTestCount, residentMeshes);
        Volatile.Write(ref _lastChunkDrawSubmissionCount, drawSubmissions);
    }

}
