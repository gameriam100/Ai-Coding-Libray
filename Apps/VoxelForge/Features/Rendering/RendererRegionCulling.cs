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

    private readonly record struct HazeLocations(int Horizon, int Upper, int Zenith, int Fog)
    {
        public static HazeLocations Of(int program) => new(
            GL.GetUniformLocation(program, "uHazeHorizon"), GL.GetUniformLocation(program, "uHazeUpper"),
            GL.GetUniformLocation(program, "uHazeZenith"), GL.GetUniformLocation(program, "uFog"));
    }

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
    }

    private void DrawChunks(RenderCameraState camera, Matrix4 view, Matrix4 projection,
        double renderDistance, double verticalRenderDistance, float aspect,
        int renderWidth, int renderHeight, bool microvoxelLodEnabled, bool atmosphericHaze)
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

        // Past this distance a microvoxel is under a pixel: custom shapes drop to
        // their larger interior faces.
        float detailEnd = (float)Math.Max(90.0, renderDistance * 0.98);
        if (!camera.Orthographic)
            detailEnd = Math.Clamp(renderWidth / (32f * MathF.Tan(camera.FieldOfViewRadians * 0.5f)), 24f, detailEnd);
        float detailEndSquared = detailEnd * detailEnd;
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
        // Geometry melts into the sky before the render distance cuts it off.
        float horizontalEnd = Math.Max(1f, (float)renderDistance);
        float verticalEnd = Math.Max(1f, (float)verticalRenderDistance);
        var fog = new Vector4(horizontalEnd * (atmosphericHaze ? 0.45f : 0.7f), horizontalEnd,
            verticalEnd * 0.75f, verticalEnd);
        if (camera.Orthographic) fog = new Vector4(1e9f, 2e9f, 1e9f, 2e9f);
        Matrix4 viewProjection = view * projection;

        GL.ActiveTexture(TextureUnit.Texture2);
        GL.BindTexture(TextureTarget.Texture3D, _lightTexture);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
        GL.Disable(EnableCap.Blend);
        GL.DepthMask(true);
        GL.BindVertexArray(_chunkVao);

        GL.UseProgram(_blockProgram);
        GL.Uniform3(_blockSunLoc, skyLighting.Item1.X, skyLighting.Item1.Y, skyLighting.Item1.Z);
        GL.Uniform1(_blockAmbientLoc, skyLighting.Item2);
        GL.Uniform1(_blockDirectLoc, skyLighting.Item3);
        GL.Uniform3(_blockSunColorLoc, skyLighting.Item4.X, skyLighting.Item4.Y, skyLighting.Item4.Z);
        GL.Uniform3(_blockCameraLoc, camera.Position.X, camera.Position.Y, camera.Position.Z);
        GL.Uniform1(_blockAtlasLoc, 0);
        GL.Uniform1(_blockLightLoc, 2);
        GL.Uniform3(_blockLightTexelLoc, 1f / LightWidth, 1f / LightWidth, 1f / (_lightLayers * 18));
        SetHazeUniforms(_blockHaze, fog);

        int visibleChunkCount = 0;
        int drawSubmissionCount = 0;
        foreach (RenderRegionEntry regionEntry in _frontToBackRegions)
        {
            if (!IsRegionInFrustum(regionEntry.Region, frustum)) continue;
            int drawn = DrawChunkRegion(regionEntry, residentChunks, frustum, viewProjection,
                camera.Position, detailEndSquared, microvoxelLodEnabled);
            if (drawn == 0) continue;
            visibleChunkCount += drawn;
            drawSubmissionCount++;
            _lastChunkDrawCalls++;
            _lastTotalDrawCalls++;
        }

        DrawDetailInstances(frustum, viewProjection, camera.Position,
            detailEndSquared, microvoxelLodEnabled);

        // The retained hybrid renderer submits indexed base geometry and
        // grouped 16^3 microvoxel DDA proxies.
        float pixelWorldSize = camera.Orthographic ? camera.OrthographicWidth / renderWidth
            : 2f * MathF.Tan(camera.FieldOfViewRadians * 0.5f) / renderWidth;
        (int rayDrawCalls, int rayChunkCount) =
            DrawRayVoxelInstances(viewProjection, camera, frustum, residentChunks, fog, pixelWorldSize,
                skyLighting.Item1, skyLighting.Item2, skyLighting.Item3, skyLighting.Item4);
        PublishChunkSubmissionMetrics(residentChunkCount,
            visibleChunkCount + rayChunkCount, drawSubmissionCount + rayDrawCalls);
        GL.BindVertexArray(0);
    }

    private bool IsChunkDrawable(in RenderChunkEntry chunk, in RenderFrustum frustum) =>
        _visibility.IsVisible(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ) &&
        frustum.IntersectsSphere(new Vector3(chunk.ChunkX * 16f + 8f, chunk.ChunkY * 16f + 8f,
            chunk.ChunkZ * 16f + 8f), 13.8565f);

    private static bool IsRegionInFrustum(GraphicsRegionKey region, RenderFrustum frustum)
    {
        const float regionBoundingRadius = 27.713f;
        Vector3 center = new(region.X * 32f + 16f, region.Y * 32f + 16f, region.Z * 32f + 16f);
        return frustum.IntersectsSphere(center, regionBoundingRadius);
    }

    private int DrawChunkRegion(RenderRegionEntry regionEntry, List<RenderChunkEntry> residentChunks,
        RenderFrustum frustum, Matrix4 viewProjection, Vector3 cameraPosition, float detailEndSquared,
        bool microvoxelLodEnabled)
    {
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
        Array.Clear(_regionLightSlots);
        GraphicsRegionKey region = regionEntry.Region;
        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunkEntry = residentChunks[regionEntry.FirstChunkIndex + i];
            _regionLightSlots[(chunkEntry.ChunkX - region.X * 2) + 2 * (chunkEntry.ChunkY - region.Y * 2) +
                4 * (chunkEntry.ChunkZ - region.Z * 2)] = chunkEntry.Mesh.LightSlot;
            if (!IsChunkDrawable(chunkEntry, frustum)) continue;
            int indexCount = chunkEntry.Mesh.IndexCount;
            if (microvoxelLodEnabled)
            {
                Vector3 delta = new Vector3(chunkEntry.ChunkX * 16f + 8f, chunkEntry.ChunkY * 16f + 8f,
                    chunkEntry.ChunkZ * 16f + 8f) - cameraPosition;
                float far = MathF.Sqrt(detailEndSquared) + 13.8565f;
                if (delta.LengthSquared > far * far) indexCount = chunkEntry.Mesh.BaseIndexCount;
            }
            if (indexCount <= 0) continue;
            _multiDrawCounts[drawCount] = indexCount;
            _multiDrawOffsets[drawCount] = IntPtr.Zero;
            _multiDrawBaseVertices[drawCount] = chunkEntry.Mesh.BaseVertex;
            drawCount++;
        }
        if (drawCount == 0) return 0;

        Matrix4 modelViewProjection = regionEntry.RegionModel * viewProjection;
        GL.UniformMatrix4(_blockModelViewProjectionLoc, true, ref modelViewProjection);
        GL.Uniform3(_blockRegionTranslationLoc,
            region.X * (float)ChunkRegionSize,
            region.Y * (float)ChunkRegionSize,
            region.Z * (float)ChunkRegionSize);
        GL.Uniform1(_blockLightSlotsLoc, 8, _regionLightSlots);
        GL.MultiDrawElementsBaseVertex(PrimitiveType.Triangles,
            _multiDrawCounts, DrawElementsType.UnsignedInt,
            _multiDrawOffsets, drawCount, _multiDrawBaseVertices);
        return drawCount;
    }

    private void PublishChunkSubmissionMetrics(int candidates, int residentMeshes, int drawSubmissions)
    {
        Volatile.Write(ref _lastChunkCandidateCount, candidates);
        Volatile.Write(ref _lastChunkResidentTestCount, residentMeshes);
        Volatile.Write(ref _lastChunkDrawSubmissionCount, drawSubmissions);
    }

}
