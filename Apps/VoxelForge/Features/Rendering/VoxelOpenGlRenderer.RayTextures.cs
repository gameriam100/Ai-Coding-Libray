using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private const int RayVoxelShapeBytes = RayVoxelShape.VoxelCount;
    private readonly Dictionary<string, RayVoxelGpuShape> _rayVoxelShapeTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<(int X, int Y, int Z), RayVoxelGpuChunk> _rayVoxelChunks = new();
    private int _rayVoxelGpuShapeCount;
    private int _rayVoxelGpuChunkCount;
    private long _rayVoxelGpuTextureBytes;
    private long _rayVoxelGpuBlockInstanceCount;
    private long _rayVoxelGpuMicroVoxelInstanceCount;

    private sealed class RayVoxelGpuShape(int texture, int references)
    {
        public int Texture { get; } = texture;
        public int References { get; set; } = references;
    }

    private sealed record RayVoxelGpuChunk(
        string[] ShapeKeys,
        int[] Textures,
        int InstanceCount,
        int BlockInstanceCount,
        int MicroVoxelInstanceCount);

    public int RayVoxelGpuShapeCount => Volatile.Read(ref _rayVoxelGpuShapeCount);
    public int RayVoxelGpuChunkCount => Volatile.Read(ref _rayVoxelGpuChunkCount);
    public long RayVoxelGpuTextureBytes => Interlocked.Read(ref _rayVoxelGpuTextureBytes);
    public long RayVoxelGpuBlockInstanceCount => Interlocked.Read(ref _rayVoxelGpuBlockInstanceCount);
    public long RayVoxelGpuMicroVoxelInstanceCount => Interlocked.Read(ref _rayVoxelGpuMicroVoxelInstanceCount);

    private bool SetChunkRayVoxelData((int X, int Y, int Z) key, RayVoxelChunkData data)
    {
        if (data.IsEmpty || data.Shapes.Length == 0)
        {
            RemoveChunkRayVoxelData(key);
            return true;
        }

        // Check the complete replacement allocation before releasing the old ray
        // payload. A budget refusal keeps the current chunk visible and avoids a
        // partially uploaded texture/instance set.
        var newShapeKeys = new HashSet<string>(StringComparer.Ordinal);
        long requiredBytes = checked((long)data.Instances.Length * RayVoxelGpuInstanceStride);
        if (_rayVoxelProxyVao == 0)
            requiredBytes = checked(requiredBytes + (long)RayVoxelProxyVertices.Length * sizeof(float));
        foreach (RayVoxelShape shape in data.Shapes)
        {
            string hash = Convert.ToHexString(SHA256.HashData(shape.Voxels.Span));
            if (!_rayVoxelShapeTextures.ContainsKey(hash) && newShapeKeys.Add(hash))
                requiredBytes = checked(requiredBytes + RayVoxelShapeBytes);
        }
        long reclaimableBytes = 0;
        if (_rayVoxelInstanceChunks.TryGetValue(key, out RayVoxelGpuInstanceChunk? oldInstances))
            reclaimableBytes += oldInstances.Bytes;
        if (_rayVoxelChunks.TryGetValue(key, out RayVoxelGpuChunk? oldChunk))
            foreach (string oldShapeKey in oldChunk.ShapeKeys)
                if (_rayVoxelShapeTextures.TryGetValue(oldShapeKey, out RayVoxelGpuShape? oldShape) &&
                    oldShape.References == 1)
                    reclaimableBytes += RayVoxelShapeBytes;

        if (requiredBytes > MemoryBudget.GpuLimitBytes - MemoryBudget.GpuBytes + reclaimableBytes)
        {
            MemoryBudget.NoteGpuRefusal(requiredBytes);
            return false;
        }

        RemoveChunkRayVoxelData(key);
        var keys = new string[data.Shapes.Length];
        var textures = new int[data.Shapes.Length];
        int acquired = 0;
        try
        {
            for (int i = 0; i < data.Shapes.Length; i++)
            {
                RayVoxelShape shape = data.Shapes[i];
                string hash = Convert.ToHexString(SHA256.HashData(shape.Voxels.Span));
                if (_rayVoxelShapeTextures.TryGetValue(hash, out RayVoxelGpuShape? cached))
                {
                    cached.References++;
                    keys[i] = hash;
                    textures[i] = cached.Texture;
                    acquired++;
                    continue;
                }

                int texture = GL.GenTexture();
                if (texture == 0)
                    throw new InvalidOperationException("OpenGL could not allocate a ray voxel shape texture.");

                try
                {
                    GL.BindTexture(TextureTarget.Texture3D, texture);
                    GL.TexImage3D(TextureTarget.Texture3D, 0, (PixelInternalFormat)0x8232,
                        RayVoxelShape.Size, RayVoxelShape.Size, RayVoxelShape.Size, 0,
                        (PixelFormat)0x8D94, PixelType.UnsignedByte, IntPtr.Zero);
                    byte[] voxels = shape.Voxels.ToArray();
                    UploadPinned(TextureTarget.Texture3D, voxels, pointer =>
                        GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0,
                            RayVoxelShape.Size, RayVoxelShape.Size, RayVoxelShape.Size,
                            (PixelFormat)0x8D94, PixelType.UnsignedByte, pointer));
                    GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                    GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                    GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                    GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                    GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
                    GL.BindTexture(TextureTarget.Texture3D, 0);
                }
                catch
                {
                    GL.BindTexture(TextureTarget.Texture3D, 0);
                    GL.DeleteTexture(texture);
                    throw;
                }

                _rayVoxelShapeTextures.Add(hash, new RayVoxelGpuShape(texture, 1));
                Interlocked.Increment(ref _rayVoxelGpuShapeCount);
                Interlocked.Add(ref _rayVoxelGpuTextureBytes, RayVoxelShapeBytes);
                keys[i] = hash;
                textures[i] = texture;
                acquired++;
                MemoryBudget.AddGpu(RayVoxelShapeBytes);
                _lastUploadedBytes += RayVoxelShapeBytes;
            }

            _rayVoxelChunks[key] = new RayVoxelGpuChunk(
                keys, textures, data.Instances.Length,
                data.BlockInstanceCount, data.MicroVoxelInstanceCount);
            Interlocked.Increment(ref _rayVoxelGpuChunkCount);
            Interlocked.Add(ref _rayVoxelGpuBlockInstanceCount, data.BlockInstanceCount);
            Interlocked.Add(ref _rayVoxelGpuMicroVoxelInstanceCount, data.MicroVoxelInstanceCount);
            SetChunkRayVoxelInstances(key, data, textures);
        }
        catch
        {
            if (_rayVoxelChunks.Remove(key, out RayVoxelGpuChunk? failedChunk))
            {
                Interlocked.Decrement(ref _rayVoxelGpuChunkCount);
                Interlocked.Add(ref _rayVoxelGpuBlockInstanceCount, -failedChunk.BlockInstanceCount);
                Interlocked.Add(ref _rayVoxelGpuMicroVoxelInstanceCount, -failedChunk.MicroVoxelInstanceCount);
            }
            RemoveChunkRayVoxelInstances(key);
            for (int i = 0; i < acquired; i++)
                ReleaseRayVoxelShape(keys[i]);
            throw;
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture3D, 0);
        }
        return true;
    }

    private void RemoveChunkRayVoxelData((int X, int Y, int Z) key)
    {
        RemoveChunkRayVoxelInstances(key);
        if (!_rayVoxelChunks.Remove(key, out RayVoxelGpuChunk? chunk)) return;
        Interlocked.Decrement(ref _rayVoxelGpuChunkCount);
        Interlocked.Add(ref _rayVoxelGpuBlockInstanceCount, -chunk.BlockInstanceCount);
        Interlocked.Add(ref _rayVoxelGpuMicroVoxelInstanceCount, -chunk.MicroVoxelInstanceCount);
        foreach (string shapeKey in chunk.ShapeKeys)
            ReleaseRayVoxelShape(shapeKey);
    }

    private void ClearChunkRayVoxelData()
    {
        foreach (RayVoxelGpuChunk chunk in _rayVoxelChunks.Values)
            foreach (string shapeKey in chunk.ShapeKeys)
                ReleaseRayVoxelShape(shapeKey);
        _rayVoxelChunks.Clear();
        Interlocked.Exchange(ref _rayVoxelGpuChunkCount, 0);
        Interlocked.Exchange(ref _rayVoxelGpuBlockInstanceCount, 0);
        Interlocked.Exchange(ref _rayVoxelGpuMicroVoxelInstanceCount, 0);
        ClearChunkRayVoxelInstances();
    }

    private void ReleaseRayVoxelShape(string key)
    {
        if (!_rayVoxelShapeTextures.TryGetValue(key, out RayVoxelGpuShape? shape)) return;
        if (--shape.References > 0) return;
        GL.DeleteTexture(shape.Texture);
        _rayVoxelShapeTextures.Remove(key);
        MemoryBudget.AddGpu(-RayVoxelShapeBytes);
        Interlocked.Decrement(ref _rayVoxelGpuShapeCount);
        Interlocked.Add(ref _rayVoxelGpuTextureBytes, -RayVoxelShapeBytes);
    }

    private void ReleaseRayVoxelTextureResources()
    {
        foreach (RayVoxelGpuShape shape in _rayVoxelShapeTextures.Values)
            GL.DeleteTexture(shape.Texture);
        if (_rayVoxelShapeTextures.Count > 0)
            MemoryBudget.AddGpu(-(long)_rayVoxelShapeTextures.Count * RayVoxelShapeBytes);
        _rayVoxelShapeTextures.Clear();
        _rayVoxelChunks.Clear();
        Interlocked.Exchange(ref _rayVoxelGpuShapeCount, 0);
        Interlocked.Exchange(ref _rayVoxelGpuChunkCount, 0);
        Interlocked.Exchange(ref _rayVoxelGpuTextureBytes, 0);
        Interlocked.Exchange(ref _rayVoxelGpuBlockInstanceCount, 0);
        Interlocked.Exchange(ref _rayVoxelGpuMicroVoxelInstanceCount, 0);
        ClearChunkRayVoxelInstances();
    }
}