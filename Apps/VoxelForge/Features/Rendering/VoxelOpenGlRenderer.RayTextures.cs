using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private readonly Dictionary<string, RayVoxelGpuShape> _rayVoxelShapeTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<(int X, int Y, int Z), RayVoxelGpuChunk> _rayVoxelChunks = new();
    private int _rayVoxelGpuShapeCount;
    private int _rayVoxelGpuChunkCount;
    private long _rayVoxelGpuTextureBytes;
    private long _rayVoxelGpuBlockInstanceCount;
    private long _rayVoxelGpuMicroVoxelInstanceCount;

    private sealed class RayVoxelGpuShape(
        int texture,
        int coarseTexture,
        int fineSummaryTexture,
        int blockLightingTexture,
        int dimension,
        int materialBits,
        int bytes,
        int references)
    {
        public int Texture { get; } = texture;
        public int CoarseTexture { get; } = coarseTexture;
        public int FineSummaryTexture { get; } = fineSummaryTexture;
        public int BlockLightingTexture { get; } = blockLightingTexture;
        public int Dimension { get; } = dimension;
        public int MaterialBits { get; } = materialBits;
        public int VoxelsPerByte => 8 / MaterialBits;
        public int CoarseStep => Dimension / 2;
        public int FineStep => Dimension / 8;
        public int Bytes { get; } = bytes;
        public int References { get; set; } = references;
    }

    private sealed record RayVoxelGpuChunk(
        string[] ShapeKeys,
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
            string hash = GetRayVoxelShapeKey(shape);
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
                    reclaimableBytes += oldShape.Bytes;

        if (requiredBytes > MemoryBudget.GpuLimitBytes - MemoryBudget.GpuBytes + reclaimableBytes)
        {
            MemoryBudget.NoteGpuRefusal(requiredBytes);
            return false;
        }

        RemoveChunkRayVoxelData(key);
        var keys = new string[data.Shapes.Length];
        var gpuShapes = new RayVoxelGpuShape[data.Shapes.Length];
        int acquired = 0;
        try
        {
            for (int i = 0; i < data.Shapes.Length; i++)
            {
                RayVoxelShape shape = data.Shapes[i];
                string hash = GetRayVoxelShapeKey(shape);
                if (_rayVoxelShapeTextures.TryGetValue(hash, out RayVoxelGpuShape? cached))
                {
                    cached.References++;
                    keys[i] = hash;
                    gpuShapes[i] = cached;
                    acquired++;
                    continue;
                }

                RayVoxelGpuShape created = CreateRayVoxelGpuShape(shape);
                _rayVoxelShapeTextures.Add(hash, created);
                Interlocked.Increment(ref _rayVoxelGpuShapeCount);
                Interlocked.Add(ref _rayVoxelGpuTextureBytes, created.Bytes);
                keys[i] = hash;
                gpuShapes[i] = created;
                acquired++;
                MemoryBudget.AddGpu(created.Bytes);
                _lastUploadedBytes += created.Bytes;
            }

            _rayVoxelChunks[key] = new RayVoxelGpuChunk(
                keys, data.Instances.Length,
                data.BlockInstanceCount, data.MicroVoxelInstanceCount);
            Interlocked.Increment(ref _rayVoxelGpuChunkCount);
            Interlocked.Add(ref _rayVoxelGpuBlockInstanceCount, data.BlockInstanceCount);
            Interlocked.Add(ref _rayVoxelGpuMicroVoxelInstanceCount, data.MicroVoxelInstanceCount);
            SetChunkRayVoxelInstances(key, data, gpuShapes);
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

    private static string GetRayVoxelShapeKey(RayVoxelShape shape) =>
        shape.Dimension.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
        shape.MaterialBits.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
        Convert.ToHexString(SHA256.HashData(shape.Voxels.Span)) + ":" +
        (shape.HasBlockLighting ? Convert.ToHexString(SHA256.HashData(shape.BlockLighting.Span)) : "no-light-volume");

    private RayVoxelGpuShape CreateRayVoxelGpuShape(RayVoxelShape shape)
    {
        int texture = 0;
        int coarseTexture = 0;
        int fineSummaryTexture = 0;
        int blockLightingTexture = 0;
        try
        {
            texture = CreateRayVoxelIntegerTexture3D(
                shape.StorageWidth, shape.Dimension, shape.Dimension, shape.Voxels.ToArray());
            if (shape.HasBlockLighting)
                blockLightingTexture = CreateRayVoxelRgbaIntegerTexture3D(
                    shape.Dimension, shape.Dimension, shape.Dimension, shape.BlockLighting.ToArray());
            if (shape.IsHierarchical)
            {
                coarseTexture = CreateRayVoxelIntegerTexture3D(2, 2, 2, shape.CoarseOccupancy.ToArray());
                fineSummaryTexture = CreateRayVoxelIntegerTexture3D(8, 8, 8, shape.FineOccupancy.ToArray());
            }

            return new RayVoxelGpuShape(
                texture, coarseTexture, fineSummaryTexture, blockLightingTexture,
                shape.Dimension, shape.MaterialBits, checked((int)shape.UploadBytes), 1);
        }
        catch
        {
            if (texture != 0) GL.DeleteTexture(texture);
            if (coarseTexture != 0) GL.DeleteTexture(coarseTexture);
            if (fineSummaryTexture != 0) GL.DeleteTexture(fineSummaryTexture);
            if (blockLightingTexture != 0) GL.DeleteTexture(blockLightingTexture);
            throw;
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture3D, 0);
        }
    }

    private int CreateRayVoxelIntegerTexture3D(int width, int height, int depth, byte[] values)
    {
        if (values.Length != checked(width * height * depth))
            throw new ArgumentException("Integer texture data length does not match its 3D dimensions.", nameof(values));

        int texture = GL.GenTexture();
        if (texture == 0)
            throw new InvalidOperationException("OpenGL could not allocate a ray voxel integer texture.");

        try
        {
            GL.BindTexture(TextureTarget.Texture3D, texture);
            GL.TexImage3D(TextureTarget.Texture3D, 0, (PixelInternalFormat)0x8232,
                width, height, depth, 0,
                (PixelFormat)0x8D94, PixelType.UnsignedByte, IntPtr.Zero);
            UploadPinned(TextureTarget.Texture3D, values, pointer =>
                GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0,
                    width, height, depth, (PixelFormat)0x8D94, PixelType.UnsignedByte, pointer));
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

    private int CreateRayVoxelRgbaIntegerTexture3D(int width, int height, int depth, byte[] values)
    {
        if (values.Length != checked(width * height * depth * 4))
            throw new ArgumentException("RGBA integer texture data length does not match its 3D dimensions.", nameof(values));

        int texture = GL.GenTexture();
        if (texture == 0)
            throw new InvalidOperationException("OpenGL could not allocate a ray voxel lighting texture.");

        try
        {
            GL.BindTexture(TextureTarget.Texture3D, texture);
            // RGBA8UI / RGBA_INTEGER: four unsigned lighting channels per block cell.
            GL.TexImage3D(TextureTarget.Texture3D, 0, (PixelInternalFormat)0x8D7C,
                width, height, depth, 0, (PixelFormat)0x8D99,
                PixelType.UnsignedByte, IntPtr.Zero);
            UploadPinned(TextureTarget.Texture3D, values, pointer =>
                GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0,
                    width, height, depth, (PixelFormat)0x8D99, PixelType.UnsignedByte, pointer));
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
        if (shape.CoarseTexture != 0) GL.DeleteTexture(shape.CoarseTexture);
        if (shape.FineSummaryTexture != 0) GL.DeleteTexture(shape.FineSummaryTexture);
        if (shape.BlockLightingTexture != 0) GL.DeleteTexture(shape.BlockLightingTexture);
        _rayVoxelShapeTextures.Remove(key);
        MemoryBudget.AddGpu(-shape.Bytes);
        Interlocked.Decrement(ref _rayVoxelGpuShapeCount);
        Interlocked.Add(ref _rayVoxelGpuTextureBytes, -shape.Bytes);
    }

    private void ReleaseRayVoxelTextureResources()
    {
        long releasedBytes = 0;
        foreach (RayVoxelGpuShape shape in _rayVoxelShapeTextures.Values)
        {
            GL.DeleteTexture(shape.Texture);
            if (shape.CoarseTexture != 0) GL.DeleteTexture(shape.CoarseTexture);
            if (shape.FineSummaryTexture != 0) GL.DeleteTexture(shape.FineSummaryTexture);
            if (shape.BlockLightingTexture != 0) GL.DeleteTexture(shape.BlockLightingTexture);
            releasedBytes += shape.Bytes;
        }
        if (releasedBytes > 0)
            MemoryBudget.AddGpu(-releasedBytes);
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