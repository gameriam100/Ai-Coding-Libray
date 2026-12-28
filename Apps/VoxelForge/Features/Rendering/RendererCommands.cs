using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    public void SetChunkMesh(int chunkX, int chunkY, int chunkZ, IndexedChunkMesh mesh)
    {
        if (_disposed) return;
        var key = (chunkX, chunkY, chunkZ);
        lock (_commandSync)
        {
            ChunkRenderCommandPolicy.SetMesh(
                _pendingChunkUploads, _pendingChunkRemovals,
                key, mesh ?? IndexedChunkMesh.Empty);
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    // Calls from the application publish immutable latest-value state. The native OpenTK renderer
    // callback drains commands while its context is current; no WPF objects cross into the backend.
    public void SetOverlayLines(float[] vertices)
    {
        if (_disposed) return;
        vertices ??= Array.Empty<float>();
        if (IsSameGeometry(ref _lastOverlayLines, vertices)) return;
        lock (_commandSync)
        {
            _pendingOverlayLines = vertices;
            _overlayLinesPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    public void SetPreviewSurfaces(float[] vertices)
    {
        if (_disposed) return;
        vertices ??= Array.Empty<float>();
        if (IsSameGeometry(ref _lastPreviewSurfaces, vertices)) return;
        lock (_commandSync)
        {
            _pendingPreviewSurfaces = vertices;
            _previewSurfacesPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    public void SetSelectionFill(float[] vertices)
    {
        if (_disposed) return;
        vertices ??= Array.Empty<float>();
        if (IsSameGeometry(ref _lastSelectionFill, vertices)) return;
        lock (_commandSync)
        {
            _pendingSelectionFill = vertices;
            _selectionFillPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    public void CancelPendingChunkUpload(int chunkX, int chunkY, int chunkZ)
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            var key = (chunkX, chunkY, chunkZ);
            ChunkRenderCommandPolicy.CancelUpload(_pendingChunkUploads, key);
            Volatile.Write(ref _pendingGpuWork, HasPendingGpuCommands_NoLock() ? 1 : 0);
        }
    }

    public void RemoveChunk(int chunkX, int chunkY, int chunkZ)
    {
        if (_disposed) return;
        var key = (chunkX, chunkY, chunkZ);
        lock (_commandSync)
        {
            ChunkRenderCommandPolicy.Remove(_pendingChunkUploads, _pendingChunkRemovals, key);
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    public void ClearChunks()
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            ChunkRenderCommandPolicy.Clear(_pendingChunkUploads, _pendingChunkRemovals);
            _clearChunksPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    public void SetTextureAtlas(IReadOnlyList<byte[]> layers, Action<bool>? completed = null)
    {
        if (_disposed)
        {
            completed?.Invoke(false);
            return;
        }
        int bytesPerLayer = TextureSize * TextureSize * 4;
        var copy = new byte[Math.Max(1, layers.Count)][];
        if (layers.Count == 0)
        {
            copy[0] = new byte[bytesPerLayer];
            Array.Fill(copy[0], (byte)255);
        }
        for (int i = 0; i < layers.Count; i++)
        {
            byte[] layer = layers[i] ?? throw new ArgumentException($"Texture layer {i} is null.", nameof(layers));
            if (layer.Length != bytesPerLayer)
                throw new ArgumentException(
                    $"Texture layer {i} must contain exactly {TextureSize}x{TextureSize} BGRA pixels ({bytesPerLayer} bytes); received {layer.Length}.",
                    nameof(layers));
            copy[i] = layer;
        }
        Action<bool>? superseded;
        lock (_commandSync)
        {
            superseded = _pendingAtlasCompletion;
            _pendingAtlasLayers = copy;
            _pendingAtlasCompletion = completed;
            _atlasUploadPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        try { superseded?.Invoke(false); } catch { }
        Invalidated?.Invoke();
    }

    public void NotifyViewportResized()
    {
        Interlocked.Exchange(ref _presentationFramebufferRefreshPending, 1);
        Invalidated?.Invoke();
    }

    private float[]? _lastOverlayLines, _lastPreviewSurfaces, _lastSelectionFill;

    private static bool IsSameGeometry(ref float[]? last, float[] next)
    {
        // The same array instance may have been edited in place, so it never matches.
        bool same = last is not null && !ReferenceEquals(last, next) && next.AsSpan().SequenceEqual(last);
        last = next;
        return same;
    }

}
