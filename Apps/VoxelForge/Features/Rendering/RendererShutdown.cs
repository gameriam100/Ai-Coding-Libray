using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    public void ReleaseGraphicsResourcesOnContextThread()
    {
        if (_graphicsResourcesReleased) return;

        // This method is called only by RenderBackendCoordinator while the OpenGL
        // context is current on its owner thread. Delete every API object here;
        // CPU-only Dispose deliberately does not issue GL commands.
        foreach (var slot in _gpuQuerySlots)
        {
            if (slot.QueryId != 0)
            {
                try { GL.DeleteQuery(slot.QueryId); } catch { }
                slot.QueryId = 0;
            }
            slot.Pending = false;
        }
        _gpuTimerQueriesSupported = false;

        _demo7RayRenderer?.Dispose();
        _demo7RayRenderer = null;
        ClearChunkRayVoxelData();
        ClearChunkDetails();
        ReleaseRayVoxelTextureResources();
        ReleaseRayVoxelProxyResources();

        foreach (var mesh in _chunks.Values)
            AccountChunkMeshRemoval(mesh);
        _chunks.Clear();
        _residentChunks.Clear();
        _residentRegions.Clear();
        _frontToBackRegions.Clear();
        DeleteVertexArraySafe(ref _chunkVao);
        DeleteBufferSafe(ref _chunkVbo);
        DeleteBufferSafe(ref _chunkEbo);
        MemoryBudget.AddGpu(-((long)_chunkVertexBufferCapacityBytes + _chunkIndexBufferCapacityBytes));
        _chunkVertexBufferCapacityBytes = 0;
        _chunkIndexBufferCapacityBytes = 0;
        Interlocked.Exchange(ref _residentChunkIndexBufferBytes, 0);
        _chunkVertexRanges.Reset();
        DeleteVertexArraySafe(ref _particleVao);
        DeleteBufferSafe(ref _particleCubeVbo);
        DeleteBufferSafe(ref _particleInstanceVbo);
        DeleteVertexArraySafe(ref _gridColorVao);
        DeleteBufferSafe(ref _gridColorVbo);
        DeleteVertexArraySafe(ref _floorVao);
        DeleteBufferSafe(ref _floorVbo);
        DeleteVertexArraySafe(ref _voidVao);
        DeleteBufferSafe(ref _voidVbo);
        DeleteVertexArraySafe(ref _presentVao);
        DeleteVertexArraySafe(ref _crosshairVao);
        DeleteBufferSafe(ref _crosshairVbo);
        DeleteVertexArraySafe(ref _overlayLineVao);
        DeleteBufferSafe(ref _overlayLineVbo);
        DeleteVertexArraySafe(ref _previewVao);
        DeleteBufferSafe(ref _previewVbo);
        DeleteVertexArraySafe(ref _selectionFillVao);
        DeleteBufferSafe(ref _selectionFillVbo);

        DeleteTextureSafe(ref _atlasTexture);
        try { DeleteScaledFramebufferResources(); } catch { }

        _skyboxMesh?.Dispose();
        _skyboxMesh = null;
        DeleteProgramSafe(ref _rayVoxelProgram);
        DeleteProgramSafe(ref _blockProgram);
        DeleteProgramSafe(ref _blockOpaqueProgram);
        DeleteProgramSafe(ref _lineProgram);
        DeleteProgramSafe(ref _particleProgram);
        DeleteProgramSafe(ref _overlayProgram);
        DeleteProgramSafe(ref _presentProgram);

        _floorVertexCount = 0;
        _voidVertexCount = 0;
        _gridColorVertexCount = 0;
        _overlayLineVertexCount = 0;
        _previewVertexCount = 0;
        _selectionFillVertexCount = 0;
        _crosshairVertexCount = 0;
        _particleFrameCount = 0;
        _initialized = false;
        Volatile.Write(ref _presentationFramebufferCaptured, 0);
        Interlocked.Exchange(ref _presentationFramebufferRefreshPending, 1);
        _graphicsResourcesReleased = true;
    }

    private static void DeleteVertexArraySafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteVertexArray(id); } catch { }
        id = 0;
    }

    private static void DeleteBufferSafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteBuffer(id); } catch { }
        id = 0;
    }

    private static void DeleteTextureSafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteTexture(id); } catch { }
        id = 0;
    }

    private static void DeleteProgramSafe(ref int id)
    {
        if (id == 0) return;
        try { GL.DeleteProgram(id); } catch { }
        id = 0;
    }

    public void Dispose()
    {
        _disposed = true;
        _renderPreparation.WorkCompleted -= _renderPreparationReadyHandler;
        _renderPreparation.Dispose();
        // Context-dependent GL objects are released by ReleaseGraphicsResourcesOnContextThread
        // before normal window shutdown. If WPF misses that callback, context destruction reclaims them.
        lock (_commandSync)
        {
            foreach (var key in _inFlightRayVoxelUploadKeys)
                _cancelledInFlightRayVoxelUploadKeys.Add(key);
            _pendingChunkUploads.Clear();
            _pendingRayVoxelUploads.Clear();
            _pendingChunkRemovals.Clear();
            _residentChunks.Clear();
            _residentRegions.Clear();
            Volatile.Write(ref _particleInstanceCount, 0);
            _particleFrameCount = 0;
            Volatile.Write(ref _pendingGpuWork, 0);
            _pendingOverlayLines = Array.Empty<float>();
            _pendingPreviewSurfaces = Array.Empty<float>();
            _pendingSelectionFill = Array.Empty<float>();
        }
        foreach (var mesh in _chunks.Values)
            AccountChunkMeshRemoval(mesh);
        _chunks.Clear();
        _residentChunks.Clear();
        _residentRegions.Clear();
    }

    private static int NextChunkBufferCapacity(int requiredBytes)
    {
        int capacity = 256;
        while (capacity < requiredBytes && capacity <= int.MaxValue / 2) capacity *= 2;
        return Math.Max(requiredBytes, capacity);
    }

    private static int NextBufferCapacity(int requiredBytes)
    {
        int capacity = 256 * 1024;
        while (capacity < requiredBytes && capacity <= int.MaxValue / 2) capacity *= 2;
        return Math.Max(requiredBytes, capacity);
    }

}
