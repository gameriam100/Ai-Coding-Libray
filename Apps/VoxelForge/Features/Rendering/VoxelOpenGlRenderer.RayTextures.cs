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

    private sealed class RayVoxelGpuShape(int texture, int references)
    {
        public int Texture { get; } = texture;
        public int References { get; set; } = references;
    }

    private sealed record RayVoxelGpuChunk(string[] ShapeKeys, int[] Textures, int InstanceCount);

    public int RayVoxelGpuShapeCount => _rayVoxelShapeTextures.Count;
    public int RayVoxelGpuChunkCount => _rayVoxelChunks.Count;
    public long RayVoxelGpuTextureBytes => (long)_rayVoxelShapeTextures.Count * RayVoxelShapeBytes;

    private bool SetChunkRayVoxelData((int X, int Y, int Z) key, RayVoxelChunkData data)
    {
        if (data.IsEmpty || data.Shapes.Length == 0)
        {
            RemoveChunkRayVoxelData(key);
            return true;
        }

        // Ray data is an optional GPU representation: the packed legacy mesh is
        // still resident and can render the chunk if the additional ray resources
        // would exceed the shared GPU budget. Check the complete allocation before
        // creating any texture or buffer so a rejected chunk cannot leave a partial
        // set of GPU objects behind.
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
            MemoryBudget.NoteGpuRefusal();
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
                keys[i] = hash;
                textures[i] = texture;
                acquired++;
                MemoryBudget.AddGpu(RayVoxelShapeBytes);
                _lastUploadedBytes += RayVoxelShapeBytes;
            }

            _rayVoxelChunks[key] = new RayVoxelGpuChunk(keys, textures, data.Instances.Length);
            SetChunkRayVoxelInstances(key, data, textures);
        }
        catch
        {
            _rayVoxelChunks.Remove(key);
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
        foreach (string shapeKey in chunk.ShapeKeys)
            ReleaseRayVoxelShape(shapeKey);
    }

    private void ClearChunkRayVoxelData()
    {
        foreach (RayVoxelGpuChunk chunk in _rayVoxelChunks.Values)
            foreach (string shapeKey in chunk.ShapeKeys)
                ReleaseRayVoxelShape(shapeKey);
        _rayVoxelChunks.Clear();
        ClearChunkRayVoxelInstances();
    }

    private void ReleaseRayVoxelShape(string key)
    {
        if (!_rayVoxelShapeTextures.TryGetValue(key, out RayVoxelGpuShape? shape)) return;
        if (--shape.References > 0) return;
        GL.DeleteTexture(shape.Texture);
        _rayVoxelShapeTextures.Remove(key);
        MemoryBudget.AddGpu(-RayVoxelShapeBytes);
    }

    private void ReleaseRayVoxelTextureResources()
    {
        foreach (RayVoxelGpuShape shape in _rayVoxelShapeTextures.Values)
            GL.DeleteTexture(shape.Texture);
        if (_rayVoxelShapeTextures.Count > 0)
            MemoryBudget.AddGpu(-(long)_rayVoxelShapeTextures.Count * RayVoxelShapeBytes);
        _rayVoxelShapeTextures.Clear();
        _rayVoxelChunks.Clear();
        ClearChunkRayVoxelInstances();
    }
}