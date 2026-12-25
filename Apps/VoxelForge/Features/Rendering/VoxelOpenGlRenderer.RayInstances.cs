using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct RayVoxelGpuInstance
{
    public byte X;
    public byte Y;
    public byte Z;
    public ushort Palette;
    public byte Sunlight;
    public byte BlockLight;
    public byte Flags;
    public byte Padding;
    public byte SunlightTop;
    public byte SunlightBottom;
    public byte SunlightPositiveX;
    public byte SunlightNegativeX;
    public byte SunlightPositiveZ;
    public byte SunlightNegativeZ;
}

internal sealed partial class VoxelOpenGlRenderer
{
    private const int RayVoxelGpuInstanceStride = 15;
    private const int RayVoxelProxyVertexCount = 36;
    private const int RayVoxelProxyVertexStride = 3 * sizeof(float);

    private static readonly float[] RayVoxelProxyVertices =
    {
        // Front
        0,0,1, 1,0,1, 1,1,1, 0,0,1, 1,1,1, 0,1,1,
        // Back
        1,0,0, 0,0,0, 0,1,0, 1,0,0, 0,1,0, 1,1,0,
        // Left
        0,0,0, 0,0,1, 0,1,1, 0,0,0, 0,1,1, 0,1,0,
        // Right
        1,0,1, 1,0,0, 1,1,0, 1,0,1, 1,1,0, 1,1,1,
        // Top
        0,1,1, 1,1,1, 1,1,0, 0,1,1, 1,1,0, 0,1,0,
        // Bottom
        0,0,0, 1,0,0, 1,0,1, 0,0,0, 1,0,1, 0,0,1
    };

    private int _rayVoxelProxyVao;
    private int _rayVoxelProxyVbo;
    private readonly Dictionary<(int X, int Y, int Z), RayVoxelGpuInstanceChunk> _rayVoxelInstanceChunks = new();
    private long _rayVoxelGpuInstanceBufferBytes;

    private readonly record struct RayVoxelInstanceDraw(
        int Texture,
        int CoarseTexture,
        int FineSummaryTexture,
        int LightingTexture,
        int Dimension,
        int MaterialBits,
        int VoxelsPerByte,
        int CoarseStep,
        int FineStep,
        int Offset,
        int Count);

    private sealed record RayVoxelGpuInstanceChunk(int Buffer, int Bytes, RayVoxelInstanceDraw[] Draws);

    public int RayVoxelGpuInstanceChunkCount => _rayVoxelInstanceChunks.Count;
    public long RayVoxelGpuInstanceBufferBytes =>
        Interlocked.Read(ref _rayVoxelGpuInstanceBufferBytes);

    private void SetChunkRayVoxelInstances((int X, int Y, int Z) key,
        RayVoxelChunkData data, RayVoxelGpuShape[] gpuShapes)
    {
        RemoveChunkRayVoxelInstances(key);
        if (data.IsEmpty) return;
        if (gpuShapes.Length != data.Shapes.Length)
            throw new ArgumentException("GPU ray shape table does not match the chunk shape table.", nameof(gpuShapes));

        int shapeCount = data.Shapes.Length;
        var counts = new int[shapeCount];
        foreach (RayVoxelInstance instance in data.Instances)
            counts[instance.ShapeIndex]++;

        var offsets = new int[shapeCount];
        int total = 0;
        for (int i = 0; i < shapeCount; i++)
        {
            offsets[i] = total;
            total = checked(total + counts[i]);
        }

        var cursors = (int[])offsets.Clone();
        var packed = new RayVoxelGpuInstance[data.Instances.Length];
        var microVoxelShapes = new bool[shapeCount];

        foreach (RayVoxelInstance instance in data.Instances)
        {
            int shape = instance.ShapeIndex;
            bool tinyVoxel = (instance.Flags &
                (RayVoxelInstanceFlags.MicroVoxel | RayVoxelInstanceFlags.HierarchicalMicroVoxelRegion)) != 0;
            if (cursors[shape] == offsets[shape])
                microVoxelShapes[shape] = tinyVoxel;
            else if (microVoxelShapes[shape] != tinyVoxel)
                throw new InvalidOperationException("A ray voxel shape batch cannot mix block and microvoxel instances.");
            packed[cursors[shape]++] = new RayVoxelGpuInstance
            {
                X = instance.X,
                Y = instance.Y,
                Z = instance.Z,
                Palette = instance.Palette,
                Sunlight = instance.Sunlight,
                BlockLight = instance.BlockLight,
                Flags = instance.Flags,
                SunlightTop = instance.SunlightTop,
                SunlightBottom = instance.SunlightBottom,
                SunlightPositiveX = instance.SunlightPositiveX,
                SunlightNegativeX = instance.SunlightNegativeX,
                SunlightPositiveZ = instance.SunlightPositiveZ,
                SunlightNegativeZ = instance.SunlightNegativeZ
            };

        }

        var draws = new List<RayVoxelInstanceDraw>(shapeCount);
        for (int i = 0; i < shapeCount; i++)
        {
            if (counts[i] == 0) continue;
            RayVoxelGpuShape gpuShape = gpuShapes[i];
            draws.Add(new RayVoxelInstanceDraw(
                gpuShape.Texture,
                gpuShape.CoarseTexture,
                gpuShape.FineSummaryTexture,
                gpuShape.BlockLightingTexture,
                gpuShape.Dimension,
                gpuShape.MaterialBits,
                gpuShape.VoxelsPerByte,
                gpuShape.CoarseStep,
                gpuShape.FineStep,
                offsets[i] * RayVoxelGpuInstanceStride,
                counts[i]));
        }

        EnsureRayVoxelProxyMesh();
        int bytes = checked(packed.Length * RayVoxelGpuInstanceStride);
        int buffer = GL.GenBuffer();
        if (buffer == 0)
            throw new InvalidOperationException("OpenGL could not allocate a ray voxel instance buffer.");
        try
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, buffer);
            GL.BufferData(BufferTarget.ArrayBuffer, bytes, packed, BufferUsageHint.StaticDraw);
            _rayVoxelInstanceChunks[key] = new RayVoxelGpuInstanceChunk(buffer, bytes, draws.ToArray());
            MemoryBudget.AddGpu(bytes);
            Interlocked.Add(ref _rayVoxelGpuInstanceBufferBytes, bytes);
            _lastUploadedBytes += bytes;
        }
        catch
        {
            GL.DeleteBuffer(buffer);
            throw;
        }
        finally
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }
    }

    private void RemoveChunkRayVoxelInstances((int X, int Y, int Z) key)
    {
        if (!_rayVoxelInstanceChunks.Remove(key, out RayVoxelGpuInstanceChunk? old)) return;
        GL.DeleteBuffer(old.Buffer);
        MemoryBudget.AddGpu(-old.Bytes);
        Interlocked.Add(ref _rayVoxelGpuInstanceBufferBytes, -old.Bytes);
    }

    private void ClearChunkRayVoxelInstances()
    {
        foreach (RayVoxelGpuInstanceChunk chunk in _rayVoxelInstanceChunks.Values)
        {
            GL.DeleteBuffer(chunk.Buffer);
            MemoryBudget.AddGpu(-chunk.Bytes);
            Interlocked.Add(ref _rayVoxelGpuInstanceBufferBytes, -chunk.Bytes);
        }
        _rayVoxelInstanceChunks.Clear();
    }

    private void EnsureRayVoxelProxyMesh()
    {
        if (_rayVoxelProxyVao != 0 && _rayVoxelProxyVbo != 0) return;
        if (_rayVoxelProxyVao != 0 || _rayVoxelProxyVbo != 0)
            throw new InvalidOperationException("The shared ray voxel proxy mesh has an incomplete published handle pair.");

        try
        {
            // The transaction helper retains local ownership until the vertex
            // buffer and all proxy attributes have initialized successfully.
            (int vao, int vbo) = GpuObjectPairTransaction.Create(
                static () => GL.GenVertexArray(),
                static () => GL.GenBuffer(),
                static (createdVao, createdVbo) =>
                {
                    GL.BindVertexArray(createdVao);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, createdVbo);
                    GL.BufferData(BufferTarget.ArrayBuffer, RayVoxelProxyVertices.Length * sizeof(float),
                        RayVoxelProxyVertices, BufferUsageHint.StaticDraw);
                    GL.EnableVertexAttribArray(0);
                    GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, RayVoxelProxyVertexStride, 0);
                    for (int attribute = 1; attribute <= 6; attribute++)
                    {
                        GL.EnableVertexAttribArray(attribute);
                        GL.VertexAttribDivisor(attribute, 1);
                    }
                },
                static handle => GL.DeleteVertexArray(handle),
                static handle => GL.DeleteBuffer(handle));

            _rayVoxelProxyVao = vao;
            _rayVoxelProxyVbo = vbo;
            MemoryBudget.AddGpu((long)RayVoxelProxyVertices.Length * sizeof(float));
        }
        finally
        {
            GL.BindVertexArray(0);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }
    }

    private void BindRayVoxelProxyInstances(int instanceBuffer, int byteOffset)
    {
        EnsureRayVoxelProxyMesh();
        GL.BindVertexArray(_rayVoxelProxyVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, instanceBuffer);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.UnsignedByte, false,
            RayVoxelGpuInstanceStride, byteOffset);
        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.UnsignedShort, false,
            RayVoxelGpuInstanceStride, byteOffset + 3);
        GL.VertexAttribPointer(3, 2, VertexAttribPointerType.UnsignedByte, true,
            RayVoxelGpuInstanceStride, byteOffset + 5);
        GL.VertexAttribPointer(4, 1, VertexAttribPointerType.UnsignedByte, false,
            RayVoxelGpuInstanceStride, byteOffset + 7);
        GL.VertexAttribPointer(5, 4, VertexAttribPointerType.UnsignedByte, true,
            RayVoxelGpuInstanceStride, byteOffset + 9);
        GL.VertexAttribPointer(6, 2, VertexAttribPointerType.UnsignedByte, true,
            RayVoxelGpuInstanceStride, byteOffset + 13);
    }

    private void ReleaseRayVoxelProxyResources()
    {
        ClearChunkRayVoxelInstances();
        DeleteVertexArraySafe(ref _rayVoxelProxyVao);
        if (_rayVoxelProxyVbo != 0)
        {
            GL.DeleteBuffer(_rayVoxelProxyVbo);
            _rayVoxelProxyVbo = 0;
            MemoryBudget.AddGpu(-((long)RayVoxelProxyVertices.Length * sizeof(float)));
        }
    }
}