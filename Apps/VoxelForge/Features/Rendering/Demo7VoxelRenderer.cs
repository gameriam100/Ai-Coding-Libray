using System;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

/// <summary>
/// Demo 7 GPU renderer: one full-screen triangle ray-marches the packed world
/// texture. It never emits per-block cube proxies or indexed block meshes.
/// </summary>
internal sealed class Demo7VoxelRenderer : IDisposable
{
    private const int PackedWidth = Demo7VoxelWorld.Width / 4;
    private const int PackedHeight = Demo7VoxelWorld.Height / 4;
    private const int PackedDepth = Demo7VoxelWorld.Depth / 8;
    private const int BrickWidth = Demo7VoxelWorld.Width / Demo7VoxelWorld.BrickSize;
    private const int BrickHeight = Demo7VoxelWorld.Height / Demo7VoxelWorld.BrickSize;
    private const int BrickDepth = Demo7VoxelWorld.Depth / Demo7VoxelWorld.BrickSize;
    private const int LargeWidth = Demo7VoxelWorld.Width / Demo7VoxelWorld.LargeSize;
    private const int LargeHeight = Demo7VoxelWorld.Height / Demo7VoxelWorld.LargeSize;
    private const int LargeDepth = Demo7VoxelWorld.Depth / Demo7VoxelWorld.LargeSize;

    private const string VertexShader = """
        #version 330 core
        void main()
        {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
            gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    private const string FragmentShader = """
        #version 330 core
        uniform usampler3D uVoxels;
        uniform usampler3D uBricks;
        uniform usampler3D uLarge;
        uniform usampler3D uMaterials;
        uniform vec3 uEye;
        uniform vec3 uForward;
        uniform vec3 uRight;
        uniform vec3 uUp;
        uniform vec2 uResolution;
        uniform vec3 uWorldSize;
        uniform float uTanHalfHorizontal;
        uniform float uTanHalfVertical;
        uniform float uMaxDistance;
        uniform float uNearPlane;
        uniform float uFarPlane;
        uniform int uMaximumTraversalSteps;
        uniform float uOrthographicWidth;
        uniform int uOrthographic;
        out vec4 FragColor;

        vec3 materialColor(uint id)
        {
            if (id == 1u) return vec3(0.25, 0.63, 0.20);
            if (id == 2u) return vec3(0.43, 0.27, 0.15);
            if (id == 3u) return vec3(0.48, 0.51, 0.55);
            if (id == 4u) return vec3(0.82, 0.73, 0.48);
            if (id == 5u) return vec3(0.40, 0.23, 0.11);
            if (id == 6u) return vec3(0.15, 0.43, 0.18);
            if (id == 7u) return vec3(0.65, 0.29, 0.22);
            if (id == 8u) return vec3(0.40, 0.72, 0.84);
            return vec3(0.80, 0.30, 0.80);
        }

        void main()
        {
            vec2 screen = (gl_FragCoord.xy * 2.0 - uResolution) / uResolution;
            float aspect = uResolution.x / max(uResolution.y, 1.0);
            vec3 direction;
            vec3 origin;
            if (uOrthographic != 0)
            {
                direction = normalize(uForward);
                origin = uEye + uRight * (screen.x * uOrthographicWidth * 0.5) +
                    uUp * (screen.y * uOrthographicWidth / max(aspect, 0.001) * 0.5);
            }
            else
            {
                direction = normalize(uForward +
                    uRight * (screen.x * uTanHalfHorizontal) +
                    uUp * (screen.y * uTanHalfVertical));
                origin = uEye;
            }

            vec3 safeDirection = direction;
            for (int axis = 0; axis < 3; axis++)
                if (abs(safeDirection[axis]) < 1e-7)
                    safeDirection[axis] = safeDirection[axis] < 0.0 ? -1e-7 : 1e-7;

            vec3 a = (vec3(0.0) - origin) / safeDirection;
            vec3 b = (uWorldSize - origin) / safeDirection;
            vec3 nearAxes = min(a, b);
            vec3 farAxes = max(a, b);
            float nearT = max(max(nearAxes.x, nearAxes.y), nearAxes.z);
            float farT = min(min(farAxes.x, farAxes.y), farAxes.z);
            farT = min(farT, uMaxDistance);
            if (farT < max(nearT, 0.0))
            {
                float sky = clamp(gl_FragCoord.y / max(uResolution.y, 1.0), 0.0, 1.0);
                FragColor = vec4(mix(vec3(0.09, 0.15, 0.24), vec3(0.42, 0.62, 0.78), sky), 1.0);
                gl_FragDepth = 1.0;
                return;
            }

            vec3 face = vec3(0.0);
            if (nearT >= 0.0)
            {
                if (nearAxes.x >= nearAxes.y && nearAxes.x >= nearAxes.z)
                    face.x = direction.x > 0.0 ? -1.0 : 1.0;
                else if (nearAxes.y >= nearAxes.z)
                    face.y = direction.y > 0.0 ? -1.0 : 1.0;
                else
                    face.z = direction.z > 0.0 ? -1.0 : 1.0;
            }

            float t = max(nearT, 0.0) + 0.0001;
            bool found = false;
            ivec3 hitCell = ivec3(0);
            uint hitMaterial = 0u;
            vec3 hitPosition = vec3(0.0);
            vec3 hitNormal = face;

            // A ray crosses no more than the sum of the world dimensions.
            // Empty 64-cubed regions and 8-cubed bricks are skipped wholesale.
            for (int stepIndex = 0; stepIndex < uMaximumTraversalSteps && t <= farT; stepIndex++)
            {
                vec3 samplePosition = origin + direction * t;
                ivec3 cell = ivec3(floor(samplePosition));
                if (any(lessThan(cell, ivec3(0))) ||
                    any(greaterThanEqual(cell, ivec3(uWorldSize))))
                    break;

                int groupSize = 1;
                if (texelFetch(uLarge, cell / 64, 0).r == 0u)
                    groupSize = 64;
                else if (texelFetch(uBricks, cell / 8, 0).r == 0u)
                    groupSize = 8;
                else
                {
                    uvec4 occupancyChannels = texelFetch(
                        uVoxels, ivec3(cell.x / 4, cell.y / 4, cell.z / 8), 0);
                    uint bit = 1u << uint((cell.y % 4) + (cell.z % 8) * 4);
                    if ((occupancyChannels[cell.x % 4] & bit) != 0u)
                    {
                        found = true;
                        hitCell = cell;
                        hitMaterial = texelFetch(uMaterials, cell, 0).r;
                        hitPosition = origin + direction * t;
                        hitNormal = face;
                        break;
                    }
                }

                ivec3 groupOrigin = (cell / groupSize) * groupSize;
                vec3 boundary = vec3(groupOrigin) +
                    step(vec3(0.0), direction) * float(groupSize);
                vec3 boundaryT = (boundary - origin) / safeDirection;
                float nextT = min(boundaryT.x, min(boundaryT.y, boundaryT.z));
                if (nextT > farT || nextT < t - 0.001)
                    break;

                float epsilon = max(0.0001, abs(nextT) * 0.000001);
                face = vec3(0.0);
                if (boundaryT.x <= nextT + epsilon)
                    face.x = direction.x > 0.0 ? -1.0 : 1.0;
                else if (boundaryT.y <= nextT + epsilon)
                    face.y = direction.y > 0.0 ? -1.0 : 1.0;
                else
                    face.z = direction.z > 0.0 ? -1.0 : 1.0;
                t = max(nextT + epsilon, t + epsilon);
            }

            if (!found)
            {
                float sky = clamp(gl_FragCoord.y / max(uResolution.y, 1.0), 0.0, 1.0);
                FragColor = vec4(mix(vec3(0.09, 0.15, 0.24), vec3(0.42, 0.62, 0.78), sky), 1.0);
                gl_FragDepth = 1.0;
                return;
            }

            if (dot(hitNormal, hitNormal) < 0.5)
            {
                vec3 magnitude = abs(direction);
                if (magnitude.x >= magnitude.y && magnitude.x >= magnitude.z)
                    hitNormal.x = -sign(direction.x);
                else if (magnitude.y >= magnitude.z)
                    hitNormal.y = -sign(direction.y);
                else
                    hitNormal.z = -sign(direction.z);
            }

            vec3 sunDirection = normalize(vec3(-0.42, 0.86, -0.30));
            float diffuse = max(dot(hitNormal, sunDirection), 0.0);
            float sideLight = hitNormal.y > 0.5 ? 1.0 :
                (hitNormal.y < -0.5 ? 0.48 : 0.72);
            vec3 color = materialColor(hitMaterial) * (0.30 + 0.70 * diffuse) * sideLight;
            float distanceToHit = length(hitPosition - uEye);
            float fog = smoothstep(uMaxDistance * 0.68, uMaxDistance, distanceToHit);
            color = mix(color, vec3(0.47, 0.62, 0.73), fog);

            float viewDepth = max(dot(hitPosition - uEye, uForward), uNearPlane);
            float ndcDepth = (uFarPlane + uNearPlane) / (uFarPlane - uNearPlane) -
                (2.0 * uFarPlane * uNearPlane) /
                ((uFarPlane - uNearPlane) * viewDepth);
            gl_FragDepth = clamp(ndcDepth * 0.5 + 0.5, 0.0, 1.0);
            FragColor = vec4(color, 1.0);
        }
        """;

    private readonly Demo7VoxelWorld _world;
    private readonly int[] _textures = new int[4];
    private int _program;
    private int _vao;
    private int _uploadedRevision = -1;
    private bool _disposed;

    public Demo7VoxelRenderer(Demo7VoxelWorld world)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
    }

    public void Draw(RenderCameraState camera, int width, int height, double renderDistance)
    {
        if (_disposed || width <= 0 || height <= 0) return;
        EnsureInitialized();
        UploadLatestWorld();

        Vector3 forward = Vector3.Normalize(camera.Forward);
        Vector3 right = Vector3.Cross(forward, Vector3.Normalize(camera.Up));
        if (right.LengthSquared < 1e-8f) right = Vector3.UnitX;
        else right = Vector3.Normalize(right);
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));
        float aspect = width / (float)height;
        float horizontalHalfFov = camera.Orthographic ? 0f : Math.Clamp(camera.FieldOfViewRadians, 0.05f, 2.8f) * 0.5f;
        float tanHorizontal = MathF.Tan(horizontalHalfFov);
        float tanVertical = camera.Orthographic ? 0f : tanHorizontal / Math.Max(aspect, 0.01f);

        GL.Disable(EnableCap.Blend);
        GL.Disable(EnableCap.CullFace);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
        GL.DepthMask(true);
        GL.UseProgram(_program);
        GL.Uniform1(GL.GetUniformLocation(_program, "uVoxels"), 0);
        GL.Uniform1(GL.GetUniformLocation(_program, "uBricks"), 1);
        GL.Uniform1(GL.GetUniformLocation(_program, "uLarge"), 2);
        GL.Uniform1(GL.GetUniformLocation(_program, "uMaterials"), 3);
        GL.Uniform3(GL.GetUniformLocation(_program, "uEye"), camera.Position);
        GL.Uniform3(GL.GetUniformLocation(_program, "uForward"), forward);
        GL.Uniform3(GL.GetUniformLocation(_program, "uRight"), right);
        GL.Uniform3(GL.GetUniformLocation(_program, "uUp"), up);
        GL.Uniform2(GL.GetUniformLocation(_program, "uResolution"), (float)width, (float)height);
        GL.Uniform3(GL.GetUniformLocation(_program, "uWorldSize"),
            Demo7VoxelWorld.Width, Demo7VoxelWorld.Height, Demo7VoxelWorld.Depth);
        GL.Uniform1(GL.GetUniformLocation(_program, "uTanHalfHorizontal"), tanHorizontal);
        GL.Uniform1(GL.GetUniformLocation(_program, "uTanHalfVertical"), tanVertical);
        GL.Uniform1(GL.GetUniformLocation(_program, "uMaxDistance"),
            (float)Math.Clamp(renderDistance, 32.0, 512.0));
        GL.Uniform1(GL.GetUniformLocation(_program, "uNearPlane"), camera.NearPlane);
        GL.Uniform1(GL.GetUniformLocation(_program, "uFarPlane"), camera.FarPlane);
        GL.Uniform1(GL.GetUniformLocation(_program, "uMaximumTraversalSteps"),
            Demo7VoxelWorld.Width + Demo7VoxelWorld.Height + Demo7VoxelWorld.Depth + 8);
        GL.Uniform1(GL.GetUniformLocation(_program, "uOrthographicWidth"), camera.OrthographicWidth);
        GL.Uniform1(GL.GetUniformLocation(_program, "uOrthographic"), camera.Orthographic ? 1 : 0);

        for (int unit = 0; unit < _textures.Length; unit++)
        {
            GL.ActiveTexture(TextureUnitAt(unit));
            GL.BindTexture(TextureTarget.Texture3D, _textures[unit]);
        }
        GL.BindVertexArray(_vao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        GL.BindVertexArray(0);
        for (int unit = _textures.Length - 1; unit >= 0; unit--)
        {
            GL.ActiveTexture(TextureUnitAt(unit));
            GL.BindTexture(TextureTarget.Texture3D, 0);
        }
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.UseProgram(0);
    }

    private void EnsureInitialized()
    {
        if (_program != 0) return;
        int vertex = Compile(ShaderType.VertexShader, VertexShader);
        int fragment = 0;
        int program = 0;
        try
        {
            fragment = Compile(ShaderType.FragmentShader, FragmentShader);
            program = GL.CreateProgram();
            GL.AttachShader(program, vertex);
            GL.AttachShader(program, fragment);
            GL.LinkProgram(program);
            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linked);
            string log = GL.GetProgramInfoLog(program);
            if (linked == 0)
                throw new InvalidOperationException("Demo 7 voxel ray program link failed: " + log);

            _program = program;
            _vao = GL.GenVertexArray();
            if (_vao == 0)
                throw new InvalidOperationException("Demo 7 could not allocate its full-screen vertex array.");
            AllocateTexture(0, (PixelInternalFormat)0x8D70,
                PackedWidth, PackedHeight, PackedDepth, (PixelFormat)0x8D99, PixelType.UnsignedInt);
            AllocateTexture(1, (PixelInternalFormat)0x8232,
                BrickWidth, BrickHeight, BrickDepth, (PixelFormat)0x8D94, PixelType.UnsignedByte);
            AllocateTexture(2, (PixelInternalFormat)0x8232,
                LargeWidth, LargeHeight, LargeDepth, (PixelFormat)0x8D94, PixelType.UnsignedByte);
            AllocateTexture(3, (PixelInternalFormat)0x8232,
                Demo7VoxelWorld.Width, Demo7VoxelWorld.Height, Demo7VoxelWorld.Depth,
                (PixelFormat)0x8D94, PixelType.UnsignedByte);
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        }
        catch
        {
            foreach (int texture in _textures)
            {
                if (texture == 0) continue;
                GL.DeleteTexture(texture);
            }
            Array.Clear(_textures);
            if (_vao != 0)
            {
                GL.DeleteVertexArray(_vao);
                _vao = 0;
            }
            if (program != 0 && program != _program) GL.DeleteProgram(program);
            if (_program != 0) GL.DeleteProgram(_program);
            _program = 0;
            throw;
        }
        finally
        {
            GL.DeleteShader(vertex);
            if (fragment != 0) GL.DeleteShader(fragment);
        }
    }

    private static int Compile(ShaderType type, string source)
    {
        source = source.TrimStart('\uFEFF', '\u200B', '\r', '\n', ' ', '\t');
        int nonAscii = source.FirstOrDefault(character => character > 0x7F);
        if (nonAscii != 0)
            throw new InvalidOperationException(
                $"Demo 7 {type} source contains non-ASCII character U+{(int)nonAscii:X4}.");

        int shader = GL.CreateShader(type);
        if (shader == 0)
            throw new InvalidOperationException("Demo 7 could not allocate a GLSL shader.");
        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out int compiled);
        string log = GL.GetShaderInfoLog(shader);
        if (compiled == 0)
        {
            GL.DeleteShader(shader);
            string numbered = string.Join(Environment.NewLine, source.Split('\n')
                .Select((line, index) => $"{index + 1:D4}: {line}"));
            string renderer = GL.GetString(StringName.Renderer) ?? "Unknown";
            string version = GL.GetString(StringName.Version) ?? "Unknown";
            string glsl = GL.GetString((StringName)0x8B8C) ?? "Unknown";
            throw new InvalidOperationException(
                $"Demo 7 {type} compilation failed on {renderer} (OpenGL {version}; GLSL {glsl}): " +
                $"{log}{Environment.NewLine}{numbered}");
        }
        return shader;
    }

    private static TextureUnit TextureUnitAt(int unit) =>
        (TextureUnit)((int)TextureUnit.Texture0 + unit);

    private void AllocateTexture(int unit, PixelInternalFormat internalFormat,
        int width, int height, int depth, PixelFormat format, PixelType type)
    {
        GL.ActiveTexture(TextureUnitAt(unit));
        int texture = GL.GenTexture();
        if (texture == 0) throw new InvalidOperationException("Demo 7 could not allocate a 3D world texture.");
        _textures[unit] = texture;
        GL.BindTexture(TextureTarget.Texture3D, texture);
        GL.TexImage3D(TextureTarget.Texture3D, 0, internalFormat,
            width, height, depth, 0, format, type, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
    }

    private void UploadLatestWorld()
    {
        if (!_world.TryGetGpuSnapshot(_uploadedRevision, out Demo7VoxelGpuSnapshot? snapshot) || snapshot is null)
            return;

        UploadUIntTexture(_textures[0], PackedWidth, PackedHeight, PackedDepth, snapshot.PackedOccupancy);
        UploadByteTexture(_textures[1], BrickWidth, BrickHeight, BrickDepth, snapshot.BrickOccupancy);
        UploadByteTexture(_textures[2], LargeWidth, LargeHeight, LargeDepth, snapshot.LargeOccupancy);
        UploadByteTexture(_textures[3], Demo7VoxelWorld.Width, Demo7VoxelWorld.Height,
            Demo7VoxelWorld.Depth, snapshot.Materials);
        _uploadedRevision = snapshot.Revision;
    }

    private static void UploadUIntTexture(int texture, int width, int height, int depth, uint[] data)
    {
        GL.BindTexture(TextureTarget.Texture3D, texture);
        GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0,
                width, height, depth, (PixelFormat)0x8D99, PixelType.UnsignedInt, pin.AddrOfPinnedObject());
        }
        finally { pin.Free(); }
    }

    private static void UploadByteTexture(int texture, int width, int height, int depth, byte[] data)
    {
        GL.BindTexture(TextureTarget.Texture3D, texture);
        GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0,
                width, height, depth, (PixelFormat)0x8D94, PixelType.UnsignedByte, pin.AddrOfPinnedObject());
        }
        finally { pin.Free(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (int texture in _textures)
            if (texture != 0) GL.DeleteTexture(texture);
        if (_vao != 0) GL.DeleteVertexArray(_vao);
        if (_program != 0) GL.DeleteProgram(_program);
    }
}
