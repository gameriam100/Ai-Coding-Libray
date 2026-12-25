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
        // Ray-only chunks intentionally do not allocate the legacy triangle VAO.
        // Do not return here: their DDA instances are submitted below.
        if (residentChunkCount == 0 || _residentRegions.Count == 0)
        {
            PublishChunkSubmissionMetrics(residentChunkCount, 0, 0);
            return;
        }

        // Fade tiny-voxel detail smoothly in the DDA shader instead of switching
        // it off at a projected-pixel threshold. Ordinary blocks and custom 3D
        // shapes remain fully opaque because the fragment LOD fade is tiny-only.
        // Preserve full tiny detail through nearby and mid-range views.
        // Begin fading only beyond 30 blocks, with a gradual transition out to 90
        // blocks (or the configured render-distance edge for larger worlds).
        const float lodFadeStart = 30.0f;
        float lodFadeEnd = (float)Math.Max(90.0, renderDistance * 0.98);
        float lodFadeStartSquared = lodFadeStart * lodFadeStart;
        float lodFadeEndSquared = lodFadeEnd * lodFadeEnd;
        float detailFadeStart = lodFadeStart;
        float detailFadeEnd = lodFadeEnd;
        if (!camera.Orthographic)
        {
            float onePixelDistance = renderWidth /
                (32f * MathF.Tan(camera.FieldOfViewRadians * 0.5f));
            detailFadeEnd = Math.Clamp(onePixelDistance, 24f, lodFadeEnd);
            detailFadeStart = Math.Max(8f, detailFadeEnd * 0.5f);
        }
        float detailFadeStartSquared = detailFadeStart * detailFadeStart;
        float detailFadeEndSquared = detailFadeEnd * detailFadeEnd;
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

        if (!VoxelRenderingMode.UseUnifiedHierarchicalRayVoxelRendering)
        {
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
                int drawn = DrawChunkRegion(regionEntry, residentChunks, frustum, viewProjection,
                    camera.Position, detailFadeEndSquared, false, microvoxelLodEnabled,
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
            GL.Uniform1(_blockLodFadeStartSquaredLoc, detailFadeStartSquared);
            GL.Uniform1(_blockLodFadeEndSquaredLoc, detailFadeEndSquared);
            for (int regionIndex = 0; regionIndex < regionCount; regionIndex++)
            {
                RenderRegionEntry regionEntry = _frontToBackRegions[regionIndex];
                if (!IsRegionInFrustum(regionEntry.Region, frustum)) continue;
                if (IsRegionInsideFadeStart(regionEntry.Region, camera.Position,
                    horizontalFadeStart, verticalFadeStart)) continue;
                int drawn = DrawChunkRegion(regionEntry, residentChunks, frustum, viewProjection,
                    camera.Position, detailFadeEndSquared, false, microvoxelLodEnabled,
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
                int drawn = DrawChunkRegion(regionEntry, residentChunks, frustum, viewProjection,
                    camera.Position, detailFadeEndSquared, true, microvoxelLodEnabled,
                    _blockModelViewProjectionLoc, _blockRegionTranslationLoc, _blockSimpleDetailLightingLoc);
                if (drawn == 0) continue;
                drawSubmissionCount++;
                _lastChunkDrawCalls++;
                _lastTotalDrawCalls++;
            }
    
            DrawDetailInstances(frustum, viewProjection, camera.Position,
                detailFadeEndSquared, microvoxelLodEnabled);
    
    
        }

        // All active voxel classes are submitted through the unified ray-DDA path.
        (int rayDrawCalls, int rayChunkCount) =
            DrawRayVoxelInstances(viewProjection, camera, frustum, residentChunks, microvoxelLodEnabled, lodFadeStartSquared, lodFadeEndSquared, horizontalFadeStart, horizontalFadeEnd, verticalFadeStart, verticalFadeEnd, skyLighting.Item1, skyLighting.Item2, skyLighting.Item3, skyLighting.Item4);
        PublishChunkSubmissionMetrics(residentChunkCount, rayChunkCount, rayDrawCalls);
        GL.BindVertexArray(0);
    }

    private static bool IsRegionInFrustum(GraphicsRegionKey region, RenderFrustum frustum)
    {
        const float regionBoundingRadius = 27.713f;
        Vector3 center = new(region.X * 32f + 16f, region.Y * 32f + 16f, region.Z * 32f + 16f);
        return frustum.IntersectsSphere(center, regionBoundingRadius);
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
        // and editor overlays). Validate both bounds and the identity of every
        // chunk in the range: a stale in-bounds count can otherwise bleed into
        // the next region after a rapid remove/reinsert batch.
        if (!ResidentRegionRangeRules.IsValid(
            regionEntry.FirstChunkIndex,
            regionEntry.ChunkCount,
            residentChunks,
            regionEntry.Region,
            static chunk => chunk.Region))
            return 0;

        int drawCount = 0;
        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunkEntry = residentChunks[regionEntry.FirstChunkIndex + i];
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

}
