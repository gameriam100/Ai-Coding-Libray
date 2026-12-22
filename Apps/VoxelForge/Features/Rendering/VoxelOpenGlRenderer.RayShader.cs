using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private int _rayVoxelProgram;
    private int _rayVoxelMvpLoc;
    private int _rayVoxelCameraLoc;
    private int _rayVoxelBlockOriginLoc;
    private int _rayVoxelShapeTextureLoc;

    private const string RayVoxelVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aProxyPosition;
        layout(location=1) in vec3 iBlockPosition;
        layout(location=2) in float iPalette;
        layout(location=3) in vec2 iLight;
        layout(location=4) in float iFlags;
        uniform mat4 uModelViewProjection;
        uniform vec3 uBlockOrigin;
        out vec3 vLocalSurface;
        out vec3 vWorldSurface;
        out vec3 vBlockOrigin;
        flat out float vPalette;
        flat out vec2 vLight;
        flat out float vFlags;
        void main()
        {
            vec3 localPosition = iBlockPosition + aProxyPosition;
            vec3 worldPosition = uBlockOrigin + localPosition;
            vLocalSurface = aProxyPosition;
            vWorldSurface = worldPosition;
            vBlockOrigin = uBlockOrigin + iBlockPosition;
            vPalette = iPalette;
            vLight = iLight;
            vFlags = iFlags;
            gl_Position = vec4(worldPosition, 1.0) * uModelViewProjection;
        }
        """;

    private const string RayVoxelFragmentShader = """
        #version 330 core
        in vec3 vLocalSurface;
        in vec3 vWorldSurface;
        in vec3 vBlockOrigin;
        flat in float vPalette;
        flat in vec2 vLight;
        flat in float vFlags;
        uniform mat4 uModelViewProjection;
        uniform vec3 uCameraPosition;
        uniform usampler3D uShape;
        out vec4 FragColor;

        bool intersectUnitBox(vec3 origin, vec3 direction, out float nearT, out float farT)
        {
            vec3 safeDirection = mix(direction, vec3(1e-7), lessThan(abs(direction), vec3(1e-7)));
            vec3 a = (vec3(0.0) - origin) / safeDirection;
            vec3 b = (vec3(1.0) - origin) / safeDirection;
            vec3 lo = min(a, b);
            vec3 hi = max(a, b);
            nearT = max(max(lo.x, lo.y), lo.z);
            farT = min(min(hi.x, hi.y), hi.z);
            return farT >= max(nearT, 0.0);
        }

        void main()
        {
            vec3 rayVector = vLocalSurface + (vBlockOrigin - uCameraPosition);
            float nearT, farT;
            if (!intersectUnitBox(uCameraPosition - vBlockOrigin, rayVector, nearT, farT))
                discard;

            float t = max(nearT, 0.0) + 1e-5;
            vec3 start = uCameraPosition - vBlockOrigin + rayVector * t;
            vec3 gridPosition = clamp(start * 16.0, vec3(0.0), vec3(15.9999));
            ivec3 cell = ivec3(floor(gridPosition));
            ivec3 stepDirection = ivec3(sign(rayVector));
            vec3 delta = 1.0 / max(abs(rayVector * 16.0), vec3(1e-7));
            vec3 boundary = vec3(cell) + step(vec3(0.0), rayVector);
            vec3 maxT = (boundary - gridPosition) / (rayVector * 16.0);
            maxT = max(maxT, vec3(0.0));

            uint material = 0u;
            vec3 hitLocal = vec3(0.0);
            bool hit = false;
            for (int i = 0; i < 48; i++)
            {
                if (any(lessThan(cell, ivec3(0))) || any(greaterThanEqual(cell, ivec3(16))))
                    break;
                material = texelFetch(uShape, ivec3(cell.x, cell.y, cell.z), 0).r;
                if (material != 0u)
                {
                    hit = true;
                    hitLocal = (vec3(cell) + vec3(0.5)) / 16.0;
                    break;
                }
                if (maxT.x < maxT.y && maxT.x < maxT.z)
                {
                    cell.x += stepDirection.x;
                    maxT.x += delta.x;
                }
                else if (maxT.y < maxT.z)
                {
                    cell.y += stepDirection.y;
                    maxT.y += delta.y;
                }
                else
                {
                    cell.z += stepDirection.z;
                    maxT.z += delta.z;
                }
            }
            if (!hit) discard;

            vec3 normal = vec3(0.0);
            vec3 absRay = abs(rayVector);
            if (absRay.x >= absRay.y && absRay.x >= absRay.z) normal.x = -sign(rayVector.x);
            else if (absRay.y >= absRay.z) normal.y = -sign(rayVector.y);
            else normal.z = -sign(rayVector.z);

            vec3 baseColor = vec3(
                0.32 + 0.62 * fract(float(material) * 0.6180339 + vPalette * 0.17),
                0.32 + 0.62 * fract(float(material) * 0.3819660 + vPalette * 0.31),
                0.32 + 0.62 * fract(float(material) * 0.7548776 + vPalette * 0.11));
            float faceLight = 0.62 + 0.38 * max(dot(normal, normalize(vec3(-0.42, 0.86, -0.30))), 0.0);
            float blockLight = max(vLight.y, 0.0);
            float sunlight = max(vLight.x, 0.0);
            vec3 color = baseColor * faceLight * max(0.22, sunlight * 0.78 + blockLight * 0.22);

            vec3 worldHit = vBlockOrigin + hitLocal;
            vec4 clip = vec4(worldHit, 1.0) * uModelViewProjection;
            gl_FragDepth = clamp((clip.z / clip.w) * 0.5 + 0.5, 0.0, 1.0);
            FragColor = vec4(color, 1.0);
        }
        """;

    private void InitializeRayVoxelShader()
    {
        _rayVoxelProgram = CreateProgram(RayVoxelVertexShader, RayVoxelFragmentShader);
        _rayVoxelMvpLoc = GL.GetUniformLocation(_rayVoxelProgram, "uModelViewProjection");
        _rayVoxelCameraLoc = GL.GetUniformLocation(_rayVoxelProgram, "uCameraPosition");
        _rayVoxelBlockOriginLoc = GL.GetUniformLocation(_rayVoxelProgram, "uBlockOrigin");
        _rayVoxelShapeTextureLoc = GL.GetUniformLocation(_rayVoxelProgram, "uShape");
    }

    private void DrawRayVoxelInstances(Matrix4 viewProjection, Vector3 cameraPosition,
        RenderFrustum frustum, IReadOnlyList<RenderChunkEntry> residentChunks)
    {
        if (_rayVoxelProgram == 0 || _rayVoxelInstanceChunks.Count == 0) return;
        GL.UseProgram(_rayVoxelProgram);
        GL.UniformMatrix4(_rayVoxelMvpLoc, true, ref viewProjection);
        GL.Uniform3(_rayVoxelCameraLoc, cameraPosition);
        GL.Uniform1(_rayVoxelShapeTextureLoc, 1);
        GL.ActiveTexture(TextureUnit.Texture1);

        bool bound = false;
        foreach (RenderChunkEntry chunk in residentChunks)
        {
            var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ);
            if (!_rayVoxelInstanceChunks.TryGetValue(key, out RayVoxelGpuInstanceChunk? instances))
                continue;
            if (!frustum.IntersectsSphere(new Vector3(
                chunk.ChunkX * 16f + 8f, chunk.ChunkY * 16f + 8f, chunk.ChunkZ * 16f + 8f), 13.8565f))
                continue;

            Vector3 chunkOrigin = new(chunk.ChunkX * 16f, chunk.ChunkY * 16f, chunk.ChunkZ * 16f);
            GL.Uniform3(_rayVoxelBlockOriginLoc, chunkOrigin);
            foreach (RayVoxelInstanceDraw draw in instances.Draws)
            {
                if (draw.Count <= 0 || !frustum.IntersectsSphere(draw.BoundsCenter, draw.BoundsRadius))
                    continue;
                if (!bound)
                {
                    BindRayVoxelProxyInstances(instances.Buffer, draw.Offset);
                    bound = true;
                }
                else
                {
                    GL.BindVertexArray(_rayVoxelProxyVao);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, instances.Buffer);
                    GL.VertexAttribPointer(1, 3, VertexAttribPointerType.UnsignedByte, false,
                        RayVoxelGpuInstanceStride, draw.Offset);
                    GL.VertexAttribPointer(2, 1, VertexAttribPointerType.UnsignedByte, false,
                        RayVoxelGpuInstanceStride, draw.Offset + 3);
                    GL.VertexAttribPointer(3, 2, VertexAttribPointerType.UnsignedByte, true,
                        RayVoxelGpuInstanceStride, draw.Offset + 4);
                    GL.VertexAttribPointer(4, 1, VertexAttribPointerType.UnsignedByte, false,
                        RayVoxelGpuInstanceStride, draw.Offset + 6);
                }
                GL.BindTexture(TextureTarget.Texture3D, draw.Texture);
                GL.DrawArraysInstanced(PrimitiveType.Triangles, 0, RayVoxelProxyVertexCount, draw.Count);
                Interlocked.Add(ref _lastCustomInstanceCount, draw.Count);
                Interlocked.Increment(ref _lastCustomInstanceBatchCount);
                _lastChunkDrawCalls++;
                _lastTotalDrawCalls++;
            }
        }

        GL.BindTexture(TextureTarget.Texture3D, 0);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindVertexArray(0);
    }
}
