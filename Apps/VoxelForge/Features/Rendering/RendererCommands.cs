using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private void InvalidateInFlightRayVoxelUpload_NoLock((int X, int Y, int Z) key)
    {
        if (_inFlightRayVoxelUploadKeys.Contains(key))
            _cancelledInFlightRayVoxelUploadKeys.Add(key);
    }

    public void SetChunkMesh(int chunkX, int chunkY, int chunkZ, IndexedChunkMesh mesh)
    {
        if (_disposed) return;
        var key = (chunkX, chunkY, chunkZ);
        lock (_commandSync)
        {
            InvalidateInFlightRayVoxelUpload_NoLock(key);
            _pendingChunkRemovals.Remove(key);
            _pendingRayVoxelUploads.Remove(key);
            _pendingChunkUploads[key] = mesh ?? IndexedChunkMesh.Empty;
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
            InvalidateInFlightRayVoxelUpload_NoLock(key);
            _pendingChunkUploads.Remove(key);
            _pendingRayVoxelUploads.Remove(key);
            Volatile.Write(ref _pendingGpuWork, HasPendingGpuCommands_NoLock() ? 1 : 0);
        }
    }

    public void RemoveChunk(int chunkX, int chunkY, int chunkZ)
    {
        if (_disposed) return;
        var key = (chunkX, chunkY, chunkZ);
        lock (_commandSync)
        {
            InvalidateInFlightRayVoxelUpload_NoLock(key);
            _pendingChunkUploads.Remove(key);
            _pendingRayVoxelUploads.Remove(key);
            _pendingChunkRemovals.Add(key);
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    public void ClearChunks()
    {
        if (_disposed) return;
        lock (_commandSync)
        {
            foreach (var key in _inFlightRayVoxelUploadKeys)
                _cancelledInFlightRayVoxelUploadKeys.Add(key);
            _pendingChunkUploads.Clear();
            _pendingRayVoxelUploads.Clear();
            _pendingChunkRemovals.Clear();
            _clearChunksPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
        Invalidated?.Invoke();
    }

    public void SetTextureAtlas(IReadOnlyList<byte[]> layers)
    {
        int count = Math.Max(1, layers.Count);
        var combined = new byte[TextureSize * TextureSize * 4 * count];
        if (layers.Count == 0)
        {
            for (int i = 0; i < TextureSize * TextureSize; i++)
            {
                int p = i * 4;
                combined[p] = 255; combined[p + 1] = 255; combined[p + 2] = 255; combined[p + 3] = 255;
            }
        }
        else
        {
            int bytesPerLayer = TextureSize * TextureSize * 4;
            for (int i = 0; i < layers.Count; i++)
            {
                byte[] layer = layers[i] ?? throw new ArgumentException($"Texture layer {i} is null.", nameof(layers));
                if (layer.Length != bytesPerLayer)
                    throw new ArgumentException(
                        $"Texture layer {i} must contain exactly {TextureSize}x{TextureSize} BGRA pixels ({bytesPerLayer} bytes); received {layer.Length}.",
                        nameof(layers));
                System.Buffer.BlockCopy(layer, 0, combined, i * bytesPerLayer, bytesPerLayer);
            }
        }
        lock (_commandSync)
        {
            _pendingAtlasPixels = combined;
            _pendingAtlasLayerCount = count;
            _atlasUploadPending = true;
            Volatile.Write(ref _pendingGpuWork, 1);
        }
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
