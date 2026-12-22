using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private const int InstanceStride = 8;
    private int _instanceVao;
    private readonly Dictionary<PackedVoxelVertex[], int> _shapeBuffers = new();
    private readonly Dictionary<PackedVoxelVertex[], int> _shapeReferences = new();
    private readonly Dictionary<int, PackedVoxelVertex[]> _shapeKeysByBuffer = new();
    private readonly Dictionary<(int X, int Y, int Z), ChunkInstances> _chunkInstances = new();
    private readonly record struct InstanceDraw(int ShapeBuffer, int IndexCount, int Offset, int Count);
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
            if (!_shapeBuffers.TryGetValue(batch.Detail, out int shapeBuffer))
            {
                int shapeBytes = batch.Detail.Length * BytesPerVertex;
                _shapeBuffers[batch.Detail] = shapeBuffer = GL.GenBuffer();
                GL.BindBuffer(BufferTarget.ArrayBuffer, shapeBuffer);
                GL.BufferData(BufferTarget.ArrayBuffer, shapeBytes, batch.Detail, BufferUsageHint.StaticDraw);
                MemoryBudget.AddGpu(shapeBytes);
                _lastUploadedBytes += shapeBytes;
                _shapeKeysByBuffer[shapeBuffer] = batch.Detail;
                _shapeReferences[batch.Detail] = 0;
            }
            draws[i] = new InstanceDraw(shapeBuffer, batch.Detail.Length / 4 * 6,
                data.Count * InstanceStride, batch.Instances.Length);
            data.AddRange(batch.Instances);
        }
        int bytes = data.Count * InstanceStride;
        int buffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, buffer);
        GL.BufferData(BufferTarget.ArrayBuffer, bytes, data.ToArray(), BufferUsageHint.StaticDraw);
        _chunkInstances[key] = new ChunkInstances(buffer, bytes, draws);
        foreach (BlockInstanceBatch batch in batches)
            _shapeReferences[batch.Detail] = _shapeReferences.GetValueOrDefault(batch.Detail) + 1;
        MemoryBudget.AddGpu(bytes);
        _lastUploadedBytes += bytes;
    }

    private void RemoveChunkInstances((int X, int Y, int Z) key)
    {
        if (!_chunkInstances.Remove(key, out ChunkInstances? old)) return;
        GL.DeleteBuffer(old.Buffer);
        MemoryBudget.AddGpu(-old.Bytes);
        foreach (InstanceDraw draw in old.Draws)
        {
            if (!_shapeKeysByBuffer.TryGetValue(draw.ShapeBuffer, out PackedVoxelVertex[]? detail)) continue;
            int references = _shapeReferences.GetValueOrDefault(detail) - 1;
            if (references > 0)
            {
                _shapeReferences[detail] = references;
                continue;
            }
            GL.DeleteBuffer(draw.ShapeBuffer);
            MemoryBudget.AddGpu(-(long)detail.Length * BytesPerVertex);
            _shapeBuffers.Remove(detail);
            _shapeReferences.Remove(detail);
            _shapeKeysByBuffer.Remove(draw.ShapeBuffer);
        }
    }

    private void ClearChunkInstances()
    {
        var keys = new List<(int X, int Y, int Z)>(_chunkInstances.Keys);
        foreach (var key in keys) RemoveChunkInstances(key);
    }

    private void ReleaseInstancingResources()
    {
        ClearChunkInstances();
        foreach (var shape in _shapeBuffers)
        {
            GL.DeleteBuffer(shape.Value);
            MemoryBudget.AddGpu(-(long)shape.Key.Length * BytesPerVertex);
        }
        _shapeBuffers.Clear();
        DeleteVertexArraySafe(ref _instanceVao);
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
            if (!bound) { BindInstanceArray(); bound = true; }
            foreach (InstanceDraw draw in instances.Draws)
            {
                GL.BindBuffer(BufferTarget.ArrayBuffer, draw.ShapeBuffer);
                ConfigurePackedChunkVertexAttributes();
                GL.BindBuffer(BufferTarget.ArrayBuffer, instances.Buffer);
                GL.VertexAttribPointer(7, 3, VertexAttribPointerType.UnsignedByte, false, InstanceStride, draw.Offset);
                GL.VertexAttribPointer(8, 1, VertexAttribPointerType.UnsignedShort, false, InstanceStride, draw.Offset + 4);
                GL.VertexAttribPointer(9, 2, VertexAttribPointerType.UnsignedByte, true, InstanceStride, draw.Offset + 6);
                GL.DrawElementsInstanced(PrimitiveType.Triangles, draw.IndexCount,
                    DrawElementsType.UnsignedInt, System.IntPtr.Zero, draw.Count);
                _lastChunkDrawCalls++;
                _lastTotalDrawCalls++;
            }
        }
        if (!bound) return;
        GL.BindVertexArray(_chunkVao);
        GL.VertexAttrib3(7, 0f, 0f, 0f);
        GL.VertexAttrib1(8, 0f);
        GL.VertexAttrib2(9, 0f, 0f);
    }

    private void BindInstanceArray()
    {
        if (_instanceVao != 0) { GL.BindVertexArray(_instanceVao); return; }
        _instanceVao = GL.GenVertexArray();
        GL.BindVertexArray(_instanceVao);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _chunkEbo);
        for (int attribute = 7; attribute <= 9; attribute++)
        {
            GL.EnableVertexAttribArray(attribute);
            GL.VertexAttribDivisor(attribute, 1);
        }
    }
}
