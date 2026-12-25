using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private void DrawPreviewSurfaces(Matrix4 view, Matrix4 projection)
    {
        if (_previewVertexCount <= 0 || _previewVao == 0) return;
        // Preview edges are solid 3D bars, so their thickness is independent
        // of driver-specific OpenGL line-width limits.
        GL.Enable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        GL.BindVertexArray(_previewVao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, _previewVertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
    }

    private void DrawSelectionFill(Matrix4 view, Matrix4 projection)
    {
        if (_selectionFillVertexCount <= 0 || _selectionFillVao == 0) return;
        // The original selection volume is intentionally visible through blocks.
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        GL.BindVertexArray(_selectionFillVao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, _selectionFillVertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.Enable(EnableCap.DepthTest);
    }

    private void DrawOverlayLines(Matrix4 view, Matrix4 projection)
    {
        if (_overlayLineVertexCount <= 0 || _overlayLineVao == 0) return;
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.LineWidth(2.25f);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        GL.BindVertexArray(_overlayLineVao);
        GL.DrawArrays(PrimitiveType.Lines, 0, _overlayLineVertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.LineWidth(1f);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.Enable(EnableCap.DepthTest);
    }

    private void DrawParticles(RenderCameraState camera, Matrix4 view, Matrix4 projection,
        double renderDistance, double verticalRenderDistance)
    {
        int sourceCount = Math.Min(_particleFrameCount, MaxParticleInstances);
        if (sourceCount == 0 || _particleVao == 0) return;

        // Keep particles inside the same horizontal and vertical fade envelope as
        // chunk geometry, so edit debris cannot remain visible beyond fading terrain.
        float horizontalFadeEnd = Math.Max(1f, (float)renderDistance);
        float verticalFadeEnd = Math.Max(1f, (float)verticalRenderDistance);
        float horizontalFadeStart = Math.Max(0f, horizontalFadeEnd - ChunkEdgeFadeWidth);
        float verticalFadeStart = Math.Max(0f, verticalFadeEnd - ChunkEdgeFadeWidth);
        int visible = 0;
        for (int i = 0; i < sourceCount; i++)
        {
            var p = _particleFrameSnapshot[i];
            float dx = p.X - camera.Position.X;
            float dy = MathF.Abs(p.Y - camera.Position.Y);
            float dz = p.Z - camera.Position.Z;
            float horizontalDistance = MathF.Sqrt(dx * dx + dz * dz);
            float horizontalFade = CalculateDistanceFade(horizontalDistance, horizontalFadeStart, horizontalFadeEnd);
            float verticalFade = CalculateDistanceFade(dy, verticalFadeStart, verticalFadeEnd);
            float alpha = p.Alpha * Math.Min(horizontalFade, verticalFade);
            if (alpha <= 0.001f) continue;

            int o = visible * ParticleFloatsPerInstance;
            _particleUploadScratch[o] = p.X; _particleUploadScratch[o + 1] = p.Y; _particleUploadScratch[o + 2] = p.Z;
            _particleUploadScratch[o + 3] = p.Size;
            _particleUploadScratch[o + 4] = p.R; _particleUploadScratch[o + 5] = p.G; _particleUploadScratch[o + 6] = p.B; _particleUploadScratch[o + 7] = alpha;
            _particleUploadScratch[o + 8] = p.RotationX; _particleUploadScratch[o + 9] = p.RotationY; _particleUploadScratch[o + 10] = p.RotationZ;
            visible++;
        }
        if (visible == 0) return;

        GL.BindVertexArray(_particleVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _particleInstanceVbo);
        int particleUploadBytes = visible * ParticleFloatsPerInstance * sizeof(float);
        OrphanAndUploadArrayBuffer(
            MaxParticleInstances * ParticleFloatsPerInstance * sizeof(float),
            particleUploadBytes, _particleUploadScratch);
        _lastUploadedBytes += particleUploadBytes;
        GL.UseProgram(_particleProgram);
        GL.UniformMatrix4(_particleViewLoc, true, ref view);
        GL.UniformMatrix4(_particleProjectionLoc, true, ref projection);
        GL.Enable(EnableCap.DepthTest);
        bool hasTransparentParticles = false;
        for (int i = 0; i < visible; i++)
            if (_particleUploadScratch[i * ParticleFloatsPerInstance + 7] < 0.999f) { hasTransparentParticles = true; break; }
        GL.DepthMask(!hasTransparentParticles);
        if (hasTransparentParticles)
        {
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        }
        else GL.Disable(EnableCap.Blend);
        GL.DrawArraysInstanced(PrimitiveType.Triangles, 0, 36, visible);
        _lastTotalDrawCalls++;
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.BindVertexArray(0);
    }

    private static float CalculateDistanceFade(float distance, float fadeStart, float fadeEnd)
    {
        if (distance <= fadeStart) return 1f;
        if (distance >= fadeEnd) return 0f;
        float t = Math.Clamp((distance - fadeStart) / Math.Max(0.001f, fadeEnd - fadeStart), 0f, 1f);
        return 1f - t * t * (3f - 2f * t);
    }

    private void RequestGridPreparation(float gridAnchorX, float gridAnchorZ,
        double renderDistance, int requestedDetail, bool showGrid, bool drawFloor, bool drawVoid, bool cacheRegions)
    {
        int detail = Math.Clamp(requestedDetail, 0, 2);
        int cameraChunkX = (int)MathF.Floor(gridAnchorX / 16f);
        int cameraChunkZ = (int)MathF.Floor(gridAnchorZ / 16f);
        // The editor grid is exactly one 16x16 chunk around the active position.
        int regionChunkSpan = 1;
        int anchorChunkX = cameraChunkX;
        int anchorChunkZ = cameraChunkZ;

        if (!showGrid && !drawFloor && !drawVoid)
        {
            _requestedGridAnchorChunkX = anchorChunkX;
            _requestedGridAnchorChunkZ = anchorChunkZ;
            _requestedGridDetail = detail;
            _requestedGridRegionChunkSpan = regionChunkSpan;
            _requestedGridShowGrid = false;
            _requestedGridRenderDistance = renderDistance;
            _requestedGridFloor = false;
            _requestedGridVoid = false;
            _gridColorVertexCount = 0;
            _floorVertexCount = 0;
            _voidVertexCount = 0;
            return;
        }
        bool sameVisibility = _requestedGridShowGrid == showGrid;
        bool sameDistance = Math.Abs(_requestedGridRenderDistance - renderDistance) < 0.5;
        bool sameFloor = _requestedGridFloor == drawFloor;
        bool sameVoid = _requestedGridVoid == drawVoid;
        bool sameVisibleGrid = !showGrid ||
            (_requestedGridAnchorChunkX == anchorChunkX && _requestedGridAnchorChunkZ == anchorChunkZ &&
             _requestedGridDetail == detail);
        bool sameRegion = _requestedGridAnchorChunkX == anchorChunkX && _requestedGridAnchorChunkZ == anchorChunkZ;
        bool sameCacheSpan = _requestedGridRegionChunkSpan == regionChunkSpan;
        if (sameVisibility && sameDistance && sameFloor && sameVoid && sameRegion && sameCacheSpan && sameVisibleGrid) return;


        _requestedGridAnchorChunkX = anchorChunkX;
        _requestedGridAnchorChunkZ = anchorChunkZ;
        _requestedGridDetail = detail;
        _requestedGridRegionChunkSpan = regionChunkSpan;
        _requestedGridShowGrid = showGrid;
        _requestedGridRenderDistance = renderDistance;
        _requestedGridFloor = drawFloor;
        _requestedGridVoid = drawVoid;
        Interlocked.Increment(ref _gridPreparationRequestCount);
        _renderPreparation.RequestGrid(anchorChunkX * 16f, anchorChunkZ * 16f,
            detail, showGrid, renderDistance, regionChunkSpan, drawFloor, drawVoid);
    }

    private static int FloorToMultiple(int value, int multiple)
    {
        int remainder = value % multiple;
        if (remainder < 0) remainder += multiple;
        return value - remainder;
    }

    private void ProcessPendingGridPreparation()
    {
        if (!_renderPreparation.HasCompleted) return;
        if (!_renderPreparation.TryTakeCompleted(out var result)) return;
        if (result.FloorVertices is { } floorVertices)
        {
            _floorVertexCount = floorVertices.Length > 0 ? UploadPositionBuffer(_floorVao, _floorVbo, floorVertices) : 0;
            if (_floorVertexCount > 0) _lastUploadedBytes += (long)floorVertices.Length * sizeof(float);
        }
        if (result.VoidVertices is { } voidVertices)
        {
            _voidVertexCount = voidVertices.Length > 0 ? UploadPositionBuffer(_voidVao, _voidVbo, voidVertices) : 0;
            if (_voidVertexCount > 0) _lastUploadedBytes += (long)voidVertices.Length * sizeof(float);
        }
        _gridStaticVertexOffset = result.StaticVertexOffset;
        UploadGridColorBuffer(result.Vertices);
        Interlocked.Increment(ref _gridBufferUploadCount);
        _lastGridBuildMilliseconds = result.BuildMilliseconds;
    }

    private void UploadGridColorBuffer(float[] vertices)
    {
        _gridColorVertexCount = vertices.Length / 7;
        if (_gridColorVertexCount == 0 || _gridColorVao == 0 || _gridColorVbo == 0) return;
        int bytes = checked(vertices.Length * sizeof(float));
        GL.BindVertexArray(_gridColorVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _gridColorVbo);
        if (bytes > _gridColorCapacityBytes)
            _gridColorCapacityBytes = Math.Max(bytes, Math.Max(4096, _gridColorCapacityBytes * 2));
        OrphanAndUploadArrayBuffer(_gridColorCapacityBytes, bytes, vertices);
        GL.BindVertexArray(0);
        _lastUploadedBytes += bytes;
    }

    private static int UploadPositionBuffer(int vao, int vbo, float[] vertices)
    {
        if (vao == 0 || vbo == 0 || vertices.Length < 3) return 0;
        if (vertices.Length % 3 != 0)
            throw new ArgumentException("Position buffer must contain complete XYZ vertices.", nameof(vertices));

        GL.BindVertexArray(vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
        GL.BufferData(BufferTarget.ArrayBuffer,
            (IntPtr)(vertices.Length * sizeof(float)), vertices, BufferUsageHint.StaticDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
        GL.BindVertexArray(0);

        return vertices.Length / 3;
    }

    private static int CreateProgram(string programName, string vertexSource, string fragmentSource)
    {
        int vertex = CompileShader(programName, ShaderType.VertexShader, vertexSource);
        int fragment;
        try
        {
            fragment = CompileShader(programName, ShaderType.FragmentShader, fragmentSource);
        }
        catch
        {
            GL.DeleteShader(vertex);
            throw;
        }

        int program = GL.CreateProgram();
        GL.AttachShader(program, vertex);
        GL.AttachShader(program, fragment);
        GL.LinkProgram(program);
        GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linked);
        string log = GL.GetProgramInfoLog(program);
        GL.DetachShader(program, vertex);
        GL.DetachShader(program, fragment);
        GL.DeleteShader(vertex);
        GL.DeleteShader(fragment);
        if (linked == 0)
        {
            GL.DeleteProgram(program);
            throw new InvalidOperationException($"OpenGL program '{programName}' link failed: {log}");
        }
        return program;
    }

    private static int CompileShader(string programName, ShaderType type, string source)
    {
        // Raw GLSL strings and external shader files can carry leading newlines or
        // a UTF-8 BOM. Keep #version at the first source line for strict drivers.
        source = source.TrimStart('\uFEFF', '\u200B', '\r', '\n', ' ', '\t');
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException($"OpenGL program '{programName}' supplied an empty {type} source.");

        int nonAsciiIndex = source.IndexOfAny(source.Where(character => character > 0x7F).Take(1).ToArray());
        if (nonAsciiIndex >= 0)
        {
            char unexpected = source[nonAsciiIndex];
            throw new InvalidOperationException(
                $"OpenGL program '{programName}' {type} source contains non-ASCII character U+{(int)unexpected:X4} at character {nonAsciiIndex + 1}. GLSL source must remain ASCII for driver compatibility.");
        }

        int shader = GL.CreateShader(type);
        if (shader == 0)
            throw new InvalidOperationException($"OpenGL could not allocate the {type} for program '{programName}'.");

        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out int compiled);
        string log = GL.GetShaderInfoLog(shader);
        if (compiled == 0)
        {
            GL.DeleteShader(shader);
            var exception = new InvalidOperationException(
                $"OpenGL program '{programName}' {type} compilation failed: {log} (source length: {source.Length} characters).");
            exception.Data["VoxelForge.ShaderProgram"] = programName;
            exception.Data["VoxelForge.ShaderType"] = type.ToString();
            exception.Data["VoxelForge.ShaderInfoLog"] = log;
            exception.Data["VoxelForge.ShaderSource"] = NumberShaderSource(source);
            exception.Data["VoxelForge.OpenGLVersion"] = GL.GetString(StringName.Version) ?? "Unknown";
            exception.Data["VoxelForge.GLSLVersion"] = GL.GetString((StringName)0x8B8C) ?? "Unknown";
            exception.Data["VoxelForge.Renderer"] = GL.GetString(StringName.Renderer) ?? "Unknown";
            throw exception;
        }
        return shader;
    }

    private static string NumberShaderSource(string source)
    {
        string[] lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Join(Environment.NewLine,
            lines.Select((line, index) => $"{index + 1:D4}: {line}"));
    }

}
