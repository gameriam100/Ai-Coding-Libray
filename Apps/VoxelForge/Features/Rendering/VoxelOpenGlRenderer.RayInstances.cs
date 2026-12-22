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

    private readonly record struct RayVoxelInstanceDraw(
        ushort ShapeIndex, int Texture, int Offset, int Count,
        Vector3 BoundsCenter, float BoundsRadius, bool MicroVoxel);

    private sealed record RayVoxelGpuInstanceChunk(int Buffer, int Bytes, RayVoxelInstanceDraw[] Draws);

    public int RayVoxelGpuInstanceChunkCount => _rayVoxelInstanceChunks.Count;
    public long RayVoxelGpuInstanceBufferBytes
    {
        get
        {
            long bytes = 0;
            foreach (RayVoxelGpuInstanceChunk chunk in _rayVoxelInstanceChunks.Values)
                bytes += chunk.Bytes;
            return bytes;
        }
    }

    private void SetChunkRayVoxelInstances((int X, int Y, int Z) key,
        RayVoxelChunkData data, int[] shapeTextures)
    {
        RemoveChunkRayVoxelInstances(key);
        if (data.IsEmpty) return;
        if (shapeTextures.Length != data.Shapes.Length)
            throw new ArgumentException("Ray shape texture table does not match the chunk shape table.", nameof(shapeTextures));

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
        var minX = new float[shapeCount];
        var minY = new float[shapeCount];
        var minZ = new float[shapeCount];
        var maxX = new float[shapeCount];
        var maxY = new float[shapeCount];
        var maxZ = new float[shapeCount];
        Array.Fill(minX, float.PositiveInfinity);
        Array.Fill(minY, float.PositiveInfinity);
        Array.Fill(minZ, float.PositiveInfinity);

        foreach (RayVoxelInstance instance in data.Instances)
        {
            int shape = instance.ShapeIndex;
            bool microVoxel = (instance.Flags & RayVoxelInstanceFlags.MicroVoxel) != 0;
            if (cursors[shape] == offsets[shape])
                microVoxelShapes[shape] = microVoxel;
            else if (microVoxelShapes[shape] != microVoxel)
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
            float coordinateScale = (instance.Flags & RayVoxelInstanceFlags.MicroVoxel) != 0 ? 1f / 16f : 1f;
            float x = instance.X * coordinateScale;
            float y = instance.Y * coordinateScale;
            float z = instance.Z * coordinateScale;
            minX[shape] = Math.Min(minX[shape], x);
            minY[shape] = Math.Min(minY[shape], y);
            minZ[shape] = Math.Min(minZ[shape], z);
            maxX[shape] = Math.Max(maxX[shape], x + coordinateScale);
            maxY[shape] = Math.Max(maxY[shape], y + coordinateScale);
            maxZ[shape] = Math.Max(maxZ[shape], z + coordinateScale);
        }

        var draws = new List<RayVoxelInstanceDraw>(shapeCount);
        float originX = key.X * 16f;
        float originY = key.Y * 16f;
        float originZ = key.Z * 16f;
        for (int i = 0; i < shapeCount; i++)
        {
            if (counts[i] == 0) continue;
            float sizeX = maxX[i] - minX[i];
            float sizeY = maxY[i] - minY[i];
            float sizeZ = maxZ[i] - minZ[i];
            Vector3 center = new(
                originX + (minX[i] + maxX[i]) * 0.5f,
                originY + (minY[i] + maxY[i]) * 0.5f,
                originZ + (minZ[i] + maxZ[i]) * 0.5f);
            float radius = 0.5f * MathF.Sqrt(sizeX * sizeX + sizeY * sizeY + sizeZ * sizeZ);
            draws.Add(new RayVoxelInstanceDraw((ushort)i, shapeTextures[i],
                offsets[i] * RayVoxelGpuInstanceStride, counts[i], center, radius, microVoxelShapes[i]));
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
    }

    private void ClearChunkRayVoxelInstances()
    {
        foreach (RayVoxelGpuInstanceChunk chunk in _rayVoxelInstanceChunks.Values)
        {
            GL.DeleteBuffer(chunk.Buffer);
            MemoryBudget.AddGpu(-chunk.Bytes);
        }
        _rayVoxelInstanceChunks.Clear();
    }

    private void EnsureRayVoxelProxyMesh()
    {
        if (_rayVoxelProxyVao != 0) return;
        _rayVoxelProxyVao = GL.GenVertexArray();
        _rayVoxelProxyVbo = GL.GenBuffer();
        if (_rayVoxelProxyVao == 0 || _rayVoxelProxyVbo == 0)
            throw new InvalidOperationException("OpenGL could not allocate the shared ray voxel proxy mesh.");

        GL.BindVertexArray(_rayVoxelProxyVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _rayVoxelProxyVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, RayVoxelProxyVertices.Length * sizeof(float),
            RayVoxelProxyVertices, BufferUsageHint.StaticDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, RayVoxelProxyVertexStride, 0);
        for (int attribute = 1; attribute <= 6; attribute++)
        {
            GL.EnableVertexAttribArray(attribute);
            GL.VertexAttribDivisor(attribute, 1);
        }
        GL.BindVertexArray(0);
        GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        MemoryBudget.AddGpu((long)RayVoxelProxyVertices.Length * sizeof(float));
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