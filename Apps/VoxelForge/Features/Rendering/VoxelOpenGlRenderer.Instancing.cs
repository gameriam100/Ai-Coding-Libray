using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private const int InstanceStride = 8;
    private readonly Dictionary<PackedVoxelVertex[], ShapeGpu> _shapeBuffers = new();
    private readonly Dictionary<(int X, int Y, int Z), ChunkInstances> _chunkInstances = new();
    private readonly record struct ShapeGpu(int Buffer, int VertexArray, int Bytes);
    private readonly record struct InstanceDraw(ShapeGpu Shape, int IndexCount, int Offset, int Count);
    private sealed record ChunkInstances(int Buffer, int Bytes, InstanceDraw[] Draws);

    private void SetChunkInstances((int X, int Y, int Z) key, BlockInstanceBatch[] batches)
    {
        RemoveChunkInstances(key);
        if (batches.Length == 0) return;
        var data = new List<BlockInstanceData>();
        var draws = new InstanceDraw[batches.Length];
        for (int i = 0; i < batches.Length; i++)
        {
            BlockInstanceBatch batch = batches[i];
            if (!_shapeBuffers.TryGetValue(batch.Detail, out ShapeGpu shape))
            {
                int shapeBytes = batch.Detail.Length * BytesPerVertex;
                int shapeBuffer = GL.GenBuffer();
                GL.BindBuffer(BufferTarget.ArrayBuffer, shapeBuffer);
                GL.BufferData(BufferTarget.ArrayBuffer, shapeBytes, batch.Detail, BufferUsageHint.StaticDraw);

                // Shape vertex attributes and the shared index buffer are immutable.
                // Keep them in a shape-specific VAO so camera frames do not repeat
                // seven vertex-attribute pointer definitions for every instance batch.
                int shapeVao = GL.GenVertexArray();
                GL.BindVertexArray(shapeVao);
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, _chunkEbo);
                GL.BindBuffer(BufferTarget.ArrayBuffer, shapeBuffer);
                ConfigurePackedChunkVertexAttributes();
                for (int attribute = 7; attribute <= 9; attribute++)
                {
                    GL.EnableVertexAttribArray(attribute);
                    GL.VertexAttribDivisor(attribute, 1);
                }
                GL.BindVertexArray(0);
                shape = new ShapeGpu(shapeBuffer, shapeVao, shapeBytes);
                _shapeBuffers[batch.Detail] = shape;
                MemoryBudget.AddGpu(shapeBytes);
                _lastUploadedBytes += shapeBytes;
            }
            draws[i] = new InstanceDraw(shape, batch.Detail.Length / 4 * 6,
                data.Count * InstanceStride, batch.Instances.Length);
            data.AddRange(batch.Instances);
        }
        int bytes = data.Count * InstanceStride;
        int buffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, buffer);
        GL.BufferData(BufferTarget.ArrayBuffer, bytes, data.ToArray(), BufferUsageHint.StaticDraw);
        _chunkInstances[key] = new ChunkInstances(buffer, bytes, draws);
        MemoryBudget.AddGpu(bytes);
        _lastUploadedBytes += bytes;
    }

    private void RemoveChunkInstances((int X, int Y, int Z) key)
    {
        if (!_chunkInstances.Remove(key, out ChunkInstances? old)) return;
        GL.DeleteBuffer(old.Buffer);
        MemoryBudget.AddGpu(-old.Bytes);
    }

    private void ClearChunkInstances()
    {
        foreach (ChunkInstances old in _chunkInstances.Values)
        {
            GL.DeleteBuffer(old.Buffer);
            MemoryBudget.AddGpu(-old.Bytes);
        }
        _chunkInstances.Clear();
    }

    private void ReleaseInstancingResources()
    {
        ClearChunkInstances();
        foreach (ShapeGpu shape in _shapeBuffers.Values)
        {
            if (shape.VertexArray != 0) GL.DeleteVertexArray(shape.VertexArray);
            GL.DeleteBuffer(shape.Buffer);
            MemoryBudget.AddGpu(-shape.Bytes);
        }
        _shapeBuffers.Clear();
    }

    private void DrawRegionInstances(RenderRegionEntry regionEntry, List<RenderChunkEntry> residentChunks,
        RenderFrustum frustum)
    {
        if (_chunkInstances.Count == 0) return;
        bool bound = false;
        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunk = residentChunks[regionEntry.FirstChunkIndex + i];
            if (!_chunkInstances.TryGetValue((chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ), out ChunkInstances? instances) ||
                !frustum.IntersectsSphere(new OpenTK.Mathematics.Vector3(
                    chunk.ChunkX * 16f + 8f, chunk.ChunkY * 16f + 8f, chunk.ChunkZ * 16f + 8f), 13.8565f))
                continue;
            GL.BindBuffer(BufferTarget.ArrayBuffer, instances.Buffer);
            foreach (InstanceDraw draw in instances.Draws)
            {
                GL.BindVertexArray(draw.Shape.VertexArray);
                GL.VertexAttribPointer(7, 3, VertexAttribPointerType.UnsignedByte, false, InstanceStride, draw.Offset);
                GL.VertexAttribPointer(8, 1, VertexAttribPointerType.UnsignedShort, false, InstanceStride, draw.Offset + 4);
                GL.VertexAttribPointer(9, 2, VertexAttribPointerType.UnsignedByte, true, InstanceStride, draw.Offset + 6);
                GL.DrawElementsInstanced(PrimitiveType.Triangles, draw.IndexCount,
                    DrawElementsType.UnsignedInt, System.IntPtr.Zero, draw.Count);
                _lastChunkDrawCalls++;
                _lastTotalDrawCalls++;
                bound = true;
            }
        }
        if (!bound) return;
        GL.BindVertexArray(_chunkVao);
        GL.VertexAttrib3(7, 0f, 0f, 0f);
        GL.VertexAttrib1(8, 0f);
        GL.VertexAttrib2(9, 0f, 0f);
    }
}
