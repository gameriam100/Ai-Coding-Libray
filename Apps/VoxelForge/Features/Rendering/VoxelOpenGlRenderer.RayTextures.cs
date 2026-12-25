using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private readonly Dictionary<string, RayVoxelGpuShape> _rayVoxelShapeTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<(int X, int Y, int Z), RayVoxelGpuChunk> _rayVoxelChunks = new();

    private sealed class RayVoxelGpuShape(int fineTexture, int twoCellTexture, int eightCellTexture, int references)
    {
        public int FineTexture { get; } = fineTexture;
        public int TwoCellTexture { get; } = twoCellTexture;
        public int EightCellTexture { get; } = eightCellTexture;
        public int References { get; set; } = references;
    }

    private sealed record RayVoxelGpuChunk(
        string[] ShapeKeys,
        int[] FineTextures,
        int[] TwoCellTextures,
        int[] EightCellTextures,
        int InstanceCount);

    public int RayVoxelGpuShapeCount => _rayVoxelShapeTextures.Count;
    public int RayVoxelGpuChunkCount => _rayVoxelChunks.Count;
    public long RayVoxelGpuTextureBytes =>
        (long)_rayVoxelShapeTextures.Count * RayVoxelShape.HierarchyBytes;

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
                requiredBytes = checked(requiredBytes + shape.UploadBytes);
        }

        long reclaimableBytes = 0;
        if (_rayVoxelInstanceChunks.TryGetValue(key, out RayVoxelGpuInstanceChunk? oldInstances))
            reclaimableBytes += oldInstances.Bytes;
        if (_rayVoxelChunks.TryGetValue(key, out RayVoxelGpuChunk? oldChunk))
            foreach (string oldShapeKey in oldChunk.ShapeKeys)
                if (_rayVoxelShapeTextures.TryGetValue(oldShapeKey, out RayVoxelGpuShape? oldShape) &&
                    oldShape.References == 1)
                    reclaimableBytes += RayVoxelShape.HierarchyBytes;

        if (requiredBytes > MemoryBudget.GpuLimitBytes - MemoryBudget.GpuBytes + reclaimableBytes)
        {
            MemoryBudget.NoteGpuRefusal(requiredBytes);
            return false;
        }

        RemoveChunkRayVoxelData(key);
        var keys = new string[data.Shapes.Length];
        var fineTextures = new int[data.Shapes.Length];
        var twoCellTextures = new int[data.Shapes.Length];
        var eightCellTextures = new int[data.Shapes.Length];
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
                    fineTextures[i] = cached.FineTexture;
                    twoCellTextures[i] = cached.TwoCellTexture;
                    eightCellTextures[i] = cached.EightCellTexture;
                    acquired++;
                    continue;
                }

                int fineTexture = 0;
                int twoCellTexture = 0;
                int eightCellTexture = 0;
                try
                {
                    fineTexture = CreateRayVoxelIntegerTexture(
                        RayVoxelShape.Size, shape.Voxels.ToArray());
                    twoCellTexture = CreateRayVoxelIntegerTexture(
                        RayVoxelShape.TwoCellSize, shape.TwoCellOccupancy.ToArray());
                    eightCellTexture = CreateRayVoxelIntegerTexture(
                        RayVoxelShape.EightCellSize, shape.EightCellOccupancy.ToArray());

                    _rayVoxelShapeTextures.Add(hash,
                        new RayVoxelGpuShape(fineTexture, twoCellTexture, eightCellTexture, 1));
                }
                catch
                {
                    DeleteRayVoxelTexture(ref fineTexture);
                    DeleteRayVoxelTexture(ref twoCellTexture);
                    DeleteRayVoxelTexture(ref eightCellTexture);
                    throw;
                }

                keys[i] = hash;
                fineTextures[i] = fineTexture;
                twoCellTextures[i] = twoCellTexture;
                eightCellTextures[i] = eightCellTexture;
                acquired++;
                MemoryBudget.AddGpu(shape.UploadBytes);
                _lastUploadedBytes += shape.UploadBytes;
            }

            _rayVoxelChunks[key] = new RayVoxelGpuChunk(
                keys, fineTextures, twoCellTextures, eightCellTextures, data.Instances.Length);
            SetChunkRayVoxelInstances(key, data, fineTextures, twoCellTextures, eightCellTextures);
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

    private static int CreateRayVoxelIntegerTexture(int edge, byte[] values)
    {
        if (values.Length != checked(edge * edge * edge))
            throw new ArgumentException("Hierarchical ray texture payload has an invalid voxel count.", nameof(values));

        int texture = GL.GenTexture();
        if (texture == 0)
            throw new InvalidOperationException("OpenGL could not allocate a hierarchical ray texture.");

        try
        {
            GL.BindTexture(TextureTarget.Texture3D, texture);
            GL.TexImage3D(TextureTarget.Texture3D, 0, (PixelInternalFormat)0x8232,
                edge, edge, edge, 0, (PixelFormat)0x8D94, PixelType.UnsignedByte, IntPtr.Zero);
            UploadPinned(TextureTarget.Texture3D, values, pointer =>
                GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0,
                    edge, edge, edge, (PixelFormat)0x8D94, PixelType.UnsignedByte, pointer));
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
            GL.BindTexture(TextureTarget.Texture3D, 0);
            return texture;
        }
        catch
        {
            GL.BindTexture(TextureTarget.Texture3D, 0);
            GL.DeleteTexture(texture);
            throw;
        }
    }

    private static void DeleteRayVoxelTexture(ref int texture)
    {
        if (texture == 0) return;
        GL.DeleteTexture(texture);
        texture = 0;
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
        GL.DeleteTexture(shape.FineTexture);
        GL.DeleteTexture(shape.TwoCellTexture);
        GL.DeleteTexture(shape.EightCellTexture);
        _rayVoxelShapeTextures.Remove(key);
        MemoryBudget.AddGpu(-RayVoxelShape.HierarchyBytes);
    }

    private void ReleaseRayVoxelTextureResources()
    {
        foreach (RayVoxelGpuShape shape in _rayVoxelShapeTextures.Values)
        {
            GL.DeleteTexture(shape.FineTexture);
            GL.DeleteTexture(shape.TwoCellTexture);
            GL.DeleteTexture(shape.EightCellTexture);
        }
        if (_rayVoxelShapeTextures.Count > 0)
            MemoryBudget.AddGpu(-(long)_rayVoxelShapeTextures.Count * RayVoxelShape.HierarchyBytes);
        _rayVoxelShapeTextures.Clear();
        _rayVoxelChunks.Clear();
        ClearChunkRayVoxelInstances();
    }
}
