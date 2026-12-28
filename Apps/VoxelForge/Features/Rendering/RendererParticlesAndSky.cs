using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private static void InitializeColorBuffer(int vao, int vbo)
    {
        GL.BindVertexArray(vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)0, IntPtr.Zero, BufferUsageHint.DynamicDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 7 * sizeof(float), 0);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 7 * sizeof(float), 3 * sizeof(float));
        GL.BindVertexArray(0);
    }

    private int UploadColorBuffer(int vao, int vbo, float[] vertices, ref int capacityBytes)
    {
        if (vao == 0 || vbo == 0) return 0;
        if (vertices.Length < 7) return 0;

        int requiredBytes = checked(vertices.Length * sizeof(float));
        GL.BindVertexArray(vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
        if (requiredBytes > capacityBytes)
            capacityBytes = NextBufferCapacity(requiredBytes);
        OrphanAndUploadArrayBuffer(capacityBytes, requiredBytes, vertices);
        GL.BindVertexArray(0);
        return vertices.Length / 7;
    }

    private static void UploadPinned(TextureTarget target, byte[] data, Action<IntPtr> upload)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try { upload(handle.AddrOfPinnedObject()); }
        finally { handle.Free(); }
    }

    public void SetParticles(IReadOnlyList<ParticleInstance> particles, int? particleCount = null)
    {
        if (_disposed) return;
        int count = Math.Clamp(particleCount ?? particles.Count, 0, Math.Min(MaxParticleInstances, particles.Count));
        bool visibleChange;
        lock (_commandSync)
        {
            visibleChange = count > 0 || _particleInstanceCount > 0;
            for (int i = 0; i < count; i++) _particleInstances[i] = particles[i];
            Volatile.Write(ref _particleInstanceCount, count);
        }
        if (visibleChange) Invalidated?.Invoke();
    }

    public bool HasLiveParticles => Volatile.Read(ref _particleInstanceCount) > 0;

    private void InitializeParticleBuffers()
    {
        float[] cube = CreateParticleCubeVertices();
        GL.BindVertexArray(_particleVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _particleCubeVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(cube.Length * sizeof(float)), cube, BufferUsageHint.StaticDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);

        GL.BindBuffer(BufferTarget.ArrayBuffer, _particleInstanceVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(MaxParticleInstances * ParticleFloatsPerInstance * sizeof(float)), IntPtr.Zero, BufferUsageHint.DynamicDraw);
        int stride = ParticleFloatsPerInstance * sizeof(float);
        GL.EnableVertexAttribArray(1); GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, 0); GL.VertexAttribDivisor(1, 1);
        GL.EnableVertexAttribArray(2); GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float)); GL.VertexAttribDivisor(2, 1);
        GL.EnableVertexAttribArray(3); GL.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, stride, 4 * sizeof(float)); GL.VertexAttribDivisor(3, 1);
        GL.EnableVertexAttribArray(4); GL.VertexAttribPointer(4, 3, VertexAttribPointerType.Float, false, stride, 8 * sizeof(float)); GL.VertexAttribDivisor(4, 1);
        GL.BindVertexArray(0);
    }

    private static float[] CreateParticleCubeVertices()
    {
        var data = new List<float>(36 * 3);
        void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            Vector3[] q = [a, b, c, a, c, d];
            foreach (var p in q) { data.Add(p.X); data.Add(p.Y); data.Add(p.Z); }
        }
        const float h = 0.5f;
        Face(new(-h,h,-h), new(-h,h,h), new(h,h,h), new(h,h,-h));
        Face(new(-h,-h,h), new(-h,-h,-h), new(h,-h,-h), new(h,-h,h));
        Face(new(h,-h,-h), new(h,h,-h), new(h,h,h), new(h,-h,h));
        Face(new(-h,-h,h), new(-h,h,h), new(-h,h,-h), new(-h,-h,-h));
        Face(new(-h,-h,h), new(h,-h,h), new(h,h,h), new(-h,h,h));
        Face(new(h,-h,-h), new(-h,-h,-h), new(-h,h,-h), new(h,h,-h));
        return data.ToArray();
    }

    public event Action? RenderWorkReady;
    public event Action? Invalidated;
    public event Action<int, IReadOnlyList<(int X, int Y, int Z)>>? ViewDistanceLowered;
    private readonly List<(int X, int Y, int Z)> _evictedChunks = new();

    private readonly Action _renderPreparationReadyHandler;

    public VoxelOpenGlRenderer(PerformancePhaseCollector phaseTimings)
    {
        _frontToBackRegionComparer = CompareRegionsFrontToBack;
        _renderPreparation = new RenderPreparationWorker(phaseTimings);
        _renderPreparationReadyHandler = () => RenderWorkReady?.Invoke();
        _renderPreparation.WorkCompleted += _renderPreparationReadyHandler;
        // The pressure level clamps the render scale, so a change needs a new frame.
        MemoryBudget.Changed += OnMemoryBudgetChanged;
    }

    private void OnMemoryBudgetChanged() => Invalidated?.Invoke();

    public double? GetSkyTime()
    {
        lock (_skyTimeSync) return _skyboxMesh?.GetTime() ?? _pendingSkyTime;
    }

    public double? GetSkyTimeSpeed()
    {
        lock (_skyTimeSync) return _skyboxMesh?.GetTimeSpeed() ?? _pendingSkyTimeSpeed;
    }

    public void SetSkyTime(double normalizedTime)
    {
        if (!double.IsFinite(normalizedTime)) return;
        lock (_skyTimeSync)
        {
            _pendingSkyTime = normalizedTime;
            _skyboxMesh?.SetTime(normalizedTime);
        }
        Invalidated?.Invoke();
    }

    public void SetSkyTimeSpeed(double multiplier)
    {
        if (!double.IsFinite(multiplier)) return;
        lock (_skyTimeSync)
        {
            _pendingSkyTimeSpeed = multiplier;
            _skyboxMesh?.SetTimeSpeed(multiplier);
        }
        Invalidated?.Invoke();
    }

    public bool HasPendingUploads
    {
        get
        {
            if (_renderPreparation.HasCompleted)
                return true;
            // Per-chunk far meshes left over by the time cap: keep drawing until uploaded.
            if (!_farChunkBuilt.IsEmpty && Volatile.Read(ref _chunkUploadsPaused) == 0)
                return true;
            if (Volatile.Read(ref _pendingGpuWork) == 0)
                return false;

            bool includeChunkUploads = Volatile.Read(ref _chunkUploadsPaused) == 0;
            lock (_commandSync)
                return HasProcessableGpuCommands_NoLock(includeChunkUploads);
        }
    }

    private void DrawVoid(Matrix4 view, Matrix4 projection)
    {
        if (_voidVertexCount <= 0) return;
        // Haze, like the lower half of the sky: empty space is never a dark slab.
        Vector3 haze = HazeColors().Horizon;
        DrawLinesOrTriangles(_voidVao, PrimitiveType.Triangles, _voidVertexCount, view, projection,
            haze.X, haze.Y, haze.Z, 1f, blend: true);
    }

    private void DrawFloor(Matrix4 view, Matrix4 projection)
    {
        if (_floorVertexCount <= 0) return;
        DrawLinesOrTriangles(_floorVao, PrimitiveType.Triangles, _floorVertexCount, view, projection,
            0.88f, 0.91f, 0.94f, 0.74f, blend: true);
    }

    private void DrawGrid(Matrix4 view, Matrix4 projection, bool showGrid, Vector3 cameraPosition, double renderDistance)
    {
        if (_gridColorVertexCount <= 0 || _gridColorVao == 0) return;
        int firstVertex = showGrid ? 0 : _gridStaticVertexOffset;
        int vertexCount = _gridColorVertexCount - firstVertex;
        if (vertexCount <= 0) return;
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.UseProgram(_overlayProgram);
        GL.UniformMatrix4(_overlayViewLoc, true, ref view);
        GL.UniformMatrix4(_overlayProjectionLoc, true, ref projection);
        // The grid geometry is already clipped to the player's current chunk.
        // Keep it fully visible there, independent of world render distance.
        GL.Uniform1(_overlayDistanceFadeEnabledLoc, 0);
        GL.BindVertexArray(_gridColorVao);
        GL.DrawArrays(PrimitiveType.Lines, firstVertex, vertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.Uniform1(_overlayDistanceFadeEnabledLoc, 0);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
    }

    private void DrawLinesOrTriangles(int vao, PrimitiveType primitive, int vertexCount,
        Matrix4 view, Matrix4 projection, float r, float g, float b, float a, bool blend)
    {
        if (vertexCount <= 0 || vao == 0) return;
        GL.UseProgram(_lineProgram);
        Matrix4 identity = Matrix4.Identity;
        GL.UniformMatrix4(_lineModelLoc, true, ref identity);
        GL.UniformMatrix4(_lineViewLoc, true, ref view);
        GL.UniformMatrix4(_lineProjectionLoc, true, ref projection);
        GL.Uniform4(_lineColorLoc, r, g, b, a);
        if (blend)
        {
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.DepthMask(false);
        }
        GL.BindVertexArray(vao);
        GL.DrawArrays(primitive, 0, vertexCount);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        if (blend)
        {
            GL.DepthMask(true);
            GL.Disable(EnableCap.Blend);
        }
    }

}
