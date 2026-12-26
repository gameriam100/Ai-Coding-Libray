using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

/// <summary>
/// Draws every visible ray chunk with one instanced box (a second draw for boxes the
/// camera is in). The fragment shader is the GLSL form of <see cref="RayVolumeTraversal"/>.
/// </summary>
internal sealed partial class VoxelOpenGlRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RayInstance
    {
        public Vector3 Origin;
        public ushort MinX, MinY, MinZ, MinPad, MaxX, MaxY, MaxZ, MaxPad;
        public uint CellSlot, LightSlot, MaskLow, MaskHigh;
    }

    private const int RayInstanceStride = 44;

    private const string RayVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aCorner;
        layout(location=1) in vec3 iOrigin;
        layout(location=2) in uvec3 iMin;
        layout(location=3) in uvec3 iMax;
        layout(location=4) in uvec4 iData;
        uniform mat4 uModelViewProjection;
        uniform int uNearProxy;
        out vec3 vWorld;
        flat out vec3 vOrigin;
        flat out ivec3 vMin;
        flat out ivec3 vMax;
        flat out uvec4 vData;
        void main()
        {
            vWorld = iOrigin + mix(vec3(iMin), vec3(iMax), aCorner) / 16.0;
            vOrigin = iOrigin;
            vMin = ivec3(iMin);
            vMax = ivec3(iMax);
            vData = iData;
            gl_Position = vec4(vWorld, 1.0) * uModelViewProjection;
            // Back faces of a box around the camera must not be depth clipped.
            if (uNearProxy != 0)
                gl_Position.z = -0.9999 * gl_Position.w;
        }
        """;

    private const string RayFragmentShader = """
        #version 330 core
        #extension GL_ARB_conservative_depth : enable
        in vec3 vWorld;
        flat in vec3 vOrigin;
        flat in ivec3 vMin;
        flat in ivec3 vMax;
        flat in uvec4 vData;
        uniform mat4 uModelViewProjection;
        uniform vec3 uCameraForward;
        uniform vec3 uPixelRight;
        uniform vec3 uPixelUp;
        uniform float uNear;
        uniform int uOrthographic;
        uniform int uMaxSteps;
        uniform usampler3D uShapeBits;
        uniform usampler3D uShapeMeta;
        uniform usampler3D uShapeMaterials;
        uniform usampler3D uCells;
        out vec4 FragColor;
        #ifdef GL_ARB_conservative_depth
        layout(depth_greater) out float gl_FragDepth;
        #endif

        """ + HazeFunctions + ShadeFunctions + """
        bool MaskBit(uvec2 mask, ivec3 p)
        {
            int bit = p.x + 4 * (p.y + 4 * p.z);
            uint word = bit < 32 ? mask.x : mask.y;
            return ((word >> uint(bit & 31)) & 1u) != 0u;
        }

        // Screen-space step of the hit point on its face plane, for mip selection.
        vec3 PlaneStep(vec3 pixel, vec3 direction, vec3 normal, float distanceFromCamera)
        {
            vec3 offset = pixel;
            if (uOrthographic == 0)
                offset = (pixel - direction * dot(direction, pixel)) *
                    dot(direction, uCameraForward) * distanceFromCamera;
            float facing = min(dot(direction, normal), -0.05);
            return offset - direction * (dot(offset, normal) / facing);
        }

        vec2 FaceUv(vec3 v, vec3 normal)
        {
            if (abs(normal.y) > 0.5) return v.xz;
            return abs(normal.x) > 0.5 ? v.zy : v.xy;
        }

        void main()
        {
            vec3 direction;
            vec3 start;
            if (uOrthographic != 0)
            {
                direction = uCameraForward;
                start = vWorld - direction * (dot(vWorld - uCameraPosition, direction) - uNear);
            }
            else
            {
                direction = normalize(vWorld - uCameraPosition);
                start = uCameraPosition + direction * (uNear / max(dot(direction, uCameraForward), 0.05));
            }

            // Everything below is in chunk microvoxels (0..256).
            vec3 o = (start - vOrigin) * 16.0;
            vec3 d = direction;
            for (int a = 0; a < 3; a++)
                if (abs(d[a]) < 1e-6) d[a] = d[a] < 0.0 ? -1e-6 : 1e-6;
            vec3 inverse = 1.0 / d;
            ivec3 forwards = ivec3(greaterThan(d, vec3(0.0)));
            float t = 0.0;
            float exitT = 1e30;
            int axis = -1;
            for (int a = 0; a < 3; a++)
            {
                float near = (float(forwards[a] != 0 ? vMin[a] : vMax[a]) - o[a]) * inverse[a];
                float far = (float(forwards[a] != 0 ? vMax[a] : vMin[a]) - o[a]) * inverse[a];
                if (near > t) { t = near; axis = a; }
                exitT = min(exitT, far);
            }
            if (t >= exitT) discard;
            ivec3 p = clamp(ivec3(floor(o + d * t)), vMin, vMax - 1);
            if (axis >= 0) p[axis] = forwards[axis] != 0 ? vMin[axis] : vMax[axis] - 1;

            // A ray starting inside opaque cubes (camera in rock) leaves them first.
            bool open = axis >= 0;
            int cellSlot = int(vData.x);
            ivec3 cellBase = ivec3(cellSlot % 16, (cellSlot / 16) % 8, cellSlot / 128) * 16;
            int lastCell = -1;
            int lastTexel = -1;
            uint cell = 0u;
            int slot = 0;
            uvec4 meta = uvec4(0u);
            uvec4 bits = uvec4(0u);
            bool hit = false;
            for (int i = 0; i < uMaxSteps; i++)
            {
                int size = 1;
                bool solid = false;
                if (!MaskBit(vData.zw, p >> 6))
                {
                    open = true;
                    size = 64;
                }
                else
                {
                    ivec3 cp = p >> 4;
                    int index = cp.x + 16 * (cp.y + 16 * cp.z);
                    bool missed = false;
                    if (index != lastCell)
                    {
                        lastCell = index;
                        lastTexel = -1;
                        cell = texelFetch(uCells, cellBase + cp, 0).r;
                        uint low = cell & 0xFFFFu;
                        if (low != 0u && low != 0xFFFFu)
                        {
                            slot = int(low) - 1;
                            meta = texelFetch(uShapeMeta, ivec3(slot & 63, (slot >> 6) & 63, slot >> 12), 0);
                            // Slab test against the shape's bounds, clipped to the proxy box.
                            uint b = meta.z;
                            ivec3 boxLow = max((cp << 4) + ivec3(uvec3(b, b >> 5u, b >> 10u) & 31u), vMin);
                            ivec3 boxHigh = min((cp << 4) + ivec3(uvec3(b >> 15u, b >> 20u, b >> 25u) & 31u), vMax);
                            vec3 near = (vec3(boxHigh + (boxLow - boxHigh) * forwards) - o) * inverse;
                            vec3 far = (vec3(boxLow + (boxHigh - boxLow) * forwards) - o) * inverse;
                            float boxEntry = max(near.x, max(near.y, near.z));
                            float boxExit = min(far.x, min(far.y, far.z));
                            missed = max(boxEntry, t) >= boxExit;
                            solid = !missed && (b & 0x40000000u) != 0u;
                            if (!missed && boxEntry > t)
                            {
                                // Start where the ray enters the bounds, never stepping backwards.
                                axis = near.x >= near.y && near.x >= near.z ? 0 : (near.y >= near.z ? 1 : 2);
                                t = boxEntry;
                                ivec3 at = clamp(ivec3(floor(o + d * t)), boxLow, boxHigh - 1);
                                at[axis] = forwards[axis] != 0 ? boxLow[axis] : boxHigh[axis] - 1;
                                p = solid ? at : max(at, p) * forwards + min(at, p) * (1 - forwards);
                            }
                            else if (solid)
                                p = clamp(p, boxLow, boxHigh - 1);
                        }
                    }
                    if ((cell & 0xFFFFu) == 0xFFFFu)
                    {
                        if (open) discard;
                        size = 16;
                    }
                    else if (cell == 0u)
                    {
                        open = true;
                        size = 16;
                    }
                    else
                    {
                        open = true;
                        ivec3 l = p & 15;
                        if (missed)
                            size = 16;
                        else if (solid)
                        {
                            hit = true;
                            break;
                        }
                        else if (!MaskBit(meta.xy, l >> 2))
                            size = 4;
                        else
                        {
                            ivec3 texel = ivec3(l.x >> 2, l.y >> 2, l.z >> 3);
                            int texelIndex = texel.x + 4 * (texel.y + 4 * texel.z);
                            if (texelIndex != lastTexel)
                            {
                                lastTexel = texelIndex;
                                ivec3 base = ivec3((slot & 63) * 4, ((slot >> 6) & 63) * 4, (slot >> 12) * 2);
                                bits = texelFetch(uShapeBits, base + texel, 0);
                            }
                            if (((bits[l.x & 3] >> uint((l.y & 3) + (l.z & 7) * 4)) & 1u) != 0u)
                            {
                                hit = true;
                                break;
                            }
                            // The 2^3 block lies in two channels of the word group just read.
                            int c = l.x & 2;
                            if ((((bits[c] | bits[c + 1]) >> uint((l.y & 2) + 4 * (l.z & 6))) & 0x33u) == 0u)
                                size = 2;
                        }
                    }
                }

                // Leave the aligned empty block through its nearest face.
                ivec3 low = p & ivec3(~(size - 1));
                ivec3 high = low + (size - 1);
                vec3 crossing = (vec3(low + forwards * size) - o) * inverse;
                axis = 0;
                float next = crossing.x;
                if (crossing.y < next) { next = crossing.y; axis = 1; }
                if (crossing.z < next) { next = crossing.z; axis = 2; }
                // Stay inside the block on the other axes and never step backwards.
                ivec3 q = clamp(ivec3(floor(o + d * next)),
                    low + (p - low) * forwards, p + (high - p) * forwards);
                q[axis] = forwards[axis] != 0 ? high[axis] + 1 : low[axis] - 1;
                p = q;
                t = max(t, next);
                if (p[axis] < vMin[axis] || p[axis] >= vMax[axis]) break;
            }
            if (!hit) discard;

            vec3 normal = vec3(0.0);
            if (axis < 0)
            {
                vec3 size = abs(d);
                axis = size.x >= size.y && size.x >= size.z ? 0 : (size.y >= size.z ? 1 : 2);
            }
            normal[axis] = d[axis] > 0.0 ? -1.0 : 1.0;

            vec3 voxel = vec3(p);
            vec3 local = clamp(o + d * t, voxel, voxel + 1.0) / 16.0;
            vec3 world = vOrigin + local;
            vec3 fromCamera = world - uCameraPosition;
            float range = length(fromCamera);
            ivec3 l = p & 15;
            int layer = int(cell >> 16);
            if (meta.w != 0u)
            {
                int m = int(meta.w) - 1;
                ivec3 base = ivec3(m & 15, (m >> 4) & 15, m >> 8) * 16;
                layer = int(texelFetch(uShapeMaterials, base + l, 0).r) - 1;
            }
            layer += normal.y > 0.5 ? 0 : (normal.y < -0.5 ? 1 : 2);
            // Same texture orientation as the chunk meshers: tiles follow the cell.
            vec2 uv = clamp(FaceUv(local - vec3(p >> 4), normal), 0.0005, 0.9995);
            vec4 texel = textureGrad(uAtlas, vec3(uv, float(layer)),
                FaceUv(PlaneStep(uPixelRight, direction, normal, range), normal),
                FaceUv(PlaneStep(uPixelUp, direction, normal, range), normal));
            vec3 color = Shade(texel.rgb, normal, ChunkLight(int(vData.y), local, normal));
            FragColor = vec4(ApplyHaze(color, fromCamera), 1.0);
            vec4 clip = vec4(world, 1.0) * uModelViewProjection;
            gl_FragDepth = clamp((clip.z / clip.w) * 0.5 + 0.5, 0.0, 1.0);
        }
        """;

    private int _rayProgram, _rayVao, _rayCubeBuffer, _rayIndexBuffer, _rayInstanceBuffer;
    private int _rayMvpLoc, _rayNearProxyLoc, _rayCameraLoc, _rayForwardLoc, _rayPixelRightLoc, _rayPixelUpLoc,
        _rayNearLoc, _rayOrthographicLoc, _rayLightTexelLoc, _raySunLoc, _rayAmbientLoc, _rayDirectLoc, _raySunColorLoc;
    private HazeLocations _rayHaze;
    private long _rayInstanceBufferBytes;
    private RayInstance[] _rayInstances = new RayInstance[256];
    private readonly List<(float Distance, RayInstance Instance, bool Inside)> _rayVisible = new();

    private void InitializeRayResources()
    {
        _rayProgram = CreateProgram(RayVertexShader, RayFragmentShader);
        int Location(string name) => GL.GetUniformLocation(_rayProgram, name);
        _rayMvpLoc = Location("uModelViewProjection");
        _rayNearProxyLoc = Location("uNearProxy");
        _rayCameraLoc = Location("uCameraPosition");
        _rayForwardLoc = Location("uCameraForward");
        _rayPixelRightLoc = Location("uPixelRight");
        _rayPixelUpLoc = Location("uPixelUp");
        _rayNearLoc = Location("uNear");
        _rayOrthographicLoc = Location("uOrthographic");
        _rayLightTexelLoc = Location("uLightTexel");
        _raySunLoc = Location("uSunDirection");
        _rayAmbientLoc = Location("uAmbientIntensity");
        _rayDirectLoc = Location("uDirectIntensity");
        _raySunColorLoc = Location("uSunColor");
        _rayHaze = HazeLocations.Of(_rayProgram);
        GL.UseProgram(_rayProgram);
        GL.Uniform1(Location("uAtlas"), 0);
        GL.Uniform1(Location("uLight"), 2);
        GL.Uniform1(Location("uShapeBits"), 3);
        GL.Uniform1(Location("uShapeMeta"), 4);
        GL.Uniform1(Location("uShapeMaterials"), 5);
        GL.Uniform1(Location("uCells"), 6);
        GL.Uniform1(Location("uMaxSteps"), RayVolumeTraversal.MaxSteps);
        GL.UseProgram(0);

        // Every sampler needs a complete texture, also before the first upload.
        ReserveStartingRayPools();

        // Corner i has bit 0 = x, 1 = y, 2 = z; faces wind counter-clockwise from outside.
        var corners = new float[24];
        for (int i = 0; i < 8; i++)
            (corners[i * 3], corners[i * 3 + 1], corners[i * 3 + 2]) = (i & 1, (i >> 1) & 1, i >> 2);
        byte[] indices =
        [
            4, 5, 7, 4, 7, 6, 1, 0, 2, 1, 2, 3, 5, 1, 3, 5, 3, 7,
            0, 4, 6, 0, 6, 2, 6, 7, 3, 6, 3, 2, 0, 1, 5, 0, 5, 4
        ];
        _rayVao = GL.GenVertexArray();
        GL.BindVertexArray(_rayVao);
        _rayCubeBuffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, _rayCubeBuffer);
        GL.BufferData(BufferTarget.ArrayBuffer, corners.Length * sizeof(float), corners, BufferUsageHint.StaticDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
        _rayIndexBuffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _rayIndexBuffer);
        GL.BufferData(BufferTarget.ElementArrayBuffer, indices.Length, indices, BufferUsageHint.StaticDraw);
        _rayInstanceBuffer = GL.GenBuffer();
        for (int location = 1; location <= 4; location++)
        {
            GL.EnableVertexAttribArray(location);
            GL.VertexAttribDivisor(location, 1);
        }
        BindRayInstances(0);
        GL.BindVertexArray(0);
    }

    // GL 3.3 has no base instance, so a second draw moves the attribute offsets.
    private void BindRayInstances(int first)
    {
        IntPtr At(int offset) => first * RayInstanceStride + offset;
        GL.BindBuffer(BufferTarget.ArrayBuffer, _rayInstanceBuffer);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, RayInstanceStride, At(0));
        GL.VertexAttribIPointer(2, 3, VertexAttribIntegerType.UnsignedShort, RayInstanceStride, At(12));
        GL.VertexAttribIPointer(3, 3, VertexAttribIntegerType.UnsignedShort, RayInstanceStride, At(20));
        GL.VertexAttribIPointer(4, 4, VertexAttribIntegerType.UnsignedInt, RayInstanceStride, At(28));
    }

    private (int DrawCalls, int Chunks) DrawRayChunks(Matrix4 viewProjection, RenderCameraState camera,
        RenderFrustum frustum, IReadOnlyList<RenderChunkEntry> residentChunks, Vector4 fog,
        Vector3 forward, Vector3 pixelRight, Vector3 pixelUp,
        Vector3 sunDirection, float ambientIntensity, float directIntensity, Vector3 sunColor)
    {
        if (_rayProgram == 0 || _rayChunks.Count == 0) return (0, 0);

        // Boxes the near plane can cut are drawn from the inside.
        float margin = camera.NearPlane * 2f + 0.05f;
        _rayVisible.Clear();
        int chunks = 0;
        foreach (RenderChunkEntry chunk in residentChunks)
        {
            if (!_rayChunks.TryGetValue((chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ), out RayChunkGpu? ray) ||
                !IsChunkDrawable(chunk, frustum) || _farDrawn.Contains(chunk.Region))
                continue;
            chunks++;
            RayChunkVolume volume = ray.Volume;
            Vector3 origin = new(chunk.ChunkX * 16f, chunk.ChunkY * 16f, chunk.ChunkZ * 16f);
            foreach (RayChunkVolume.Bounds box in volume.Boxes)
            {
                Vector3 min = origin + new Vector3(box.MinX, box.MinY, box.MinZ) / 16f;
                Vector3 max = origin + new Vector3(box.MaxX, box.MaxY, box.MaxZ) / 16f;
                bool inside;
                if (camera.Orthographic)
                {
                    Vector3 nearest = new(forward.X > 0 ? min.X : max.X, forward.Y > 0 ? min.Y : max.Y,
                        forward.Z > 0 ? min.Z : max.Z);
                    inside = Vector3.Dot(nearest - camera.Position, forward) < margin;
                }
                else
                    inside = camera.Position.X > min.X - margin && camera.Position.X < max.X + margin &&
                        camera.Position.Y > min.Y - margin && camera.Position.Y < max.Y + margin &&
                        camera.Position.Z > min.Z - margin && camera.Position.Z < max.Z + margin;
                Vector3 center = (min + max) * 0.5f - camera.Position;
                float distance = camera.Orthographic ? Vector3.Dot(center, forward) : center.LengthSquared;
                _rayVisible.Add((distance, new RayInstance
                {
                    Origin = origin,
                    MinX = (ushort)box.MinX, MinY = (ushort)box.MinY, MinZ = (ushort)box.MinZ,
                    MaxX = (ushort)box.MaxX, MaxY = (ushort)box.MaxY, MaxZ = (ushort)box.MaxZ,
                    CellSlot = (uint)ray.CellSlot, LightSlot = (uint)chunk.Mesh.LightSlot,
                    MaskLow = (uint)volume.CoarseMask, MaskHigh = (uint)(volume.CoarseMask >> 32)
                }, inside));
            }
        }
        int count = _rayVisible.Count;
        if (count == 0) return (0, 0);

        // Outside boxes front to back so depth rejects hidden pixels early.
        _rayVisible.Sort(static (a, b) => a.Inside != b.Inside
            ? a.Inside.CompareTo(b.Inside) : a.Distance.CompareTo(b.Distance));
        if (_rayInstances.Length < count) _rayInstances = new RayInstance[Math.Max(count, _rayInstances.Length * 2)];
        int outside = 0;
        for (int i = 0; i < count; i++)
        {
            _rayInstances[i] = _rayVisible[i].Instance;
            if (!_rayVisible[i].Inside) outside++;
        }

        GL.UseProgram(_rayProgram);
        GL.UniformMatrix4(_rayMvpLoc, true, ref viewProjection);
        GL.Uniform3(_rayCameraLoc, camera.Position);
        GL.Uniform3(_rayForwardLoc, forward);
        GL.Uniform3(_rayPixelRightLoc, pixelRight);
        GL.Uniform3(_rayPixelUpLoc, pixelUp);
        GL.Uniform1(_rayNearLoc, camera.NearPlane);
        GL.Uniform1(_rayOrthographicLoc, camera.Orthographic ? 1 : 0);
        GL.Uniform3(_rayLightTexelLoc, 1f / _light.Width, 1f / _light.Height, 1f / _light.Depth);
        GL.Uniform3(_raySunLoc, sunDirection);
        GL.Uniform1(_rayAmbientLoc, ambientIntensity);
        GL.Uniform1(_rayDirectLoc, directIntensity);
        GL.Uniform3(_raySunColorLoc, sunColor);
        SetHazeUniforms(_rayHaze, fog);
        _shapeBits.Bind(TextureUnit.Texture3);
        _shapeMeta.Bind(TextureUnit.Texture4);
        _shapeMaterials.Bind(TextureUnit.Texture5);
        _cells.Bind(TextureUnit.Texture6);
        GL.ActiveTexture(TextureUnit.Texture0);

        GL.BindVertexArray(_rayVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _rayInstanceBuffer);
        long bytes = (long)_rayInstances.Length * RayInstanceStride;
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)bytes, IntPtr.Zero, BufferUsageHint.StreamDraw);
        MemoryBudget.AddGpu(bytes - _rayInstanceBufferBytes);
        _rayInstanceBufferBytes = bytes;
        GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, count * RayInstanceStride, _rayInstances);
        _lastUploadedBytes += (long)count * RayInstanceStride;

        GL.Enable(EnableCap.CullFace);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
        GL.DepthMask(true);
        int draws = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            int first = pass == 0 ? 0 : outside, instances = pass == 0 ? outside : count - outside;
            if (instances == 0) continue;
            GL.CullFace(pass == 0 ? TriangleFace.Back : TriangleFace.Front);
            GL.Uniform1(_rayNearProxyLoc, pass);
            BindRayInstances(first);
            GL.DrawElementsInstanced(PrimitiveType.Triangles, 36, DrawElementsType.UnsignedByte, IntPtr.Zero, instances);
            draws++;
        }
        GL.CullFace(TriangleFace.Back);
        GL.Disable(EnableCap.CullFace);
        GL.BindVertexArray(0);

        Interlocked.Exchange(ref _lastRayVoxelInstanceCount, count);
        Volatile.Write(ref _lastRayVoxelBatchCount, draws);
        Interlocked.Exchange(ref _lastRayVoxelProxyVertexCount, 36L * count);
        _lastChunkDrawCalls += draws;
        _lastTotalDrawCalls += draws;
        return (draws, chunks);
    }

    private void ReleaseRayResources()
    {
        ClearRayChunks();
        _shapeBits.Delete();
        _shapeMeta.Delete();
        _shapeMaterials.Delete();
        _cells.Delete();
        if (_rayVao != 0) GL.DeleteVertexArray(_rayVao);
        foreach (int buffer in new[] { _rayCubeBuffer, _rayIndexBuffer, _rayInstanceBuffer })
            if (buffer != 0) GL.DeleteBuffer(buffer);
        MemoryBudget.AddGpu(-_rayInstanceBufferBytes);
        _rayInstanceBufferBytes = 0;
        if (_rayProgram != 0) GL.DeleteProgram(_rayProgram);
        _rayVao = _rayCubeBuffer = _rayIndexBuffer = _rayInstanceBuffer = _rayProgram = 0;
    }
}
