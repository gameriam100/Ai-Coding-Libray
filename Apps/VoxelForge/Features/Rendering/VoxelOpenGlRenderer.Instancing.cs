using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private const int InstanceStride = 8;
    private int _instanceVao;
    private readonly Dictionary<PackedVoxelVertex[], int> _shapeBuffers = new();
    private readonly Dictionary<(int X, int Y, int Z), ChunkInstances> _chunkInstances = new();
    private readonly record struct InstanceDraw(
        int ShapeBuffer, int IndexCount, int Offset, int Count, Vector3 BoundsCenter, float BoundsRadius);
    private sealed record ChunkInstances(int Buffer, int Bytes, InstanceDraw[] Draws);

    private void SetChunkInstances((int X, int Y, int Z) key, BlockInstanceBatch[] batches)
    {
        RemoveChunkInstances(key);
        if (batches.Length == 0) return;
        var data = new List<BlockInstanceData>();
        var draws = new InstanceDraw[batches.Length];
        int regionX = key.X >= 0 ? key.X / 2 : (key.X - 1) / 2;
        int regionY = key.Y >= 0 ? key.Y / 2 : (key.Y - 1) / 2;
        int regionZ = key.Z >= 0 ? key.Z / 2 : (key.Z - 1) / 2;
        float originX = regionX * 32f;
        float originY = regionY * 32f;
        float originZ = regionZ * 32f;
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
            }

            byte minX = byte.MaxValue, minY = byte.MaxValue, minZ = byte.MaxValue;
            byte maxX = 0, maxY = 0, maxZ = 0;
            foreach (BlockInstanceData instance in batch.Instances)
            {
                minX = Math.Min(minX, instance.X);
                minY = Math.Min(minY, instance.Y);
                minZ = Math.Min(minZ, instance.Z);
                maxX = Math.Max(maxX, instance.X);
                maxY = Math.Max(maxY, instance.Y);
                maxZ = Math.Max(maxZ, instance.Z);
            }

            Vector3 boundsCenter = new(
                originX + (minX + maxX + 1f) * 0.5f,
                originY + (minY + maxY + 1f) * 0.5f,
                originZ + (minZ + maxZ + 1f) * 0.5f);
            float boundsX = maxX - minX + 1f;
            float boundsY = maxY - minY + 1f;
            float boundsZ = maxZ - minZ + 1f;
            float boundsRadius = 0.5f * MathF.Sqrt(
                boundsX * boundsX + boundsY * boundsY + boundsZ * boundsZ);

            draws[i] = new InstanceDraw(shapeBuffer, batch.Detail.Length / 4 * 6,
                data.Count * InstanceStride, batch.Instances.Length, boundsCenter, boundsRadius);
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
        ClearChunkRayVoxelData();
        ReleaseRayVoxelTextureResources();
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
        RenderFrustum frustum, Vector3 cameraPosition, float lodFadeEndSquared, bool microvoxelLodEnabled)
    {
        if (_chunkInstances.Count == 0) return;
        // Instanced block-detail quads are closed, opaque surfaces. Cull their
        // back faces for this pass only; the main chunk mesh remains two-sided.
        GL.Enable(EnableCap.CullFace);
        GL.CullFace(CullFaceMode.Back);
        bool bound = false;
        for (int i = 0; i < regionEntry.ChunkCount; i++)
        {
            RenderChunkEntry chunk = residentChunks[regionEntry.FirstChunkIndex + i];
            if (!_chunkInstances.TryGetValue((chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ), out ChunkInstances? instances) ||
                !frustum.IntersectsSphere(new Vector3(
                    chunk.ChunkX * 16f + 8f, chunk.ChunkY * 16f + 8f, chunk.ChunkZ * 16f + 8f), 13.8565f))
                continue;
            foreach (InstanceDraw draw in instances.Draws)
            {
                // Shape batches can occupy only a small part of a chunk. Test their
                // precomputed world-space bounds before binding attributes or issuing GL.
                if (draw.Count <= 0 || !frustum.IntersectsSphere(draw.BoundsCenter, draw.BoundsRadius))
                    continue;
                // Custom 3D detail uses the same distance budget as microvoxel
                // geometry. The outer block surfaces remain in the base pass,
                // preserving the silhouette while distant internal detail is skipped.
                if (microvoxelLodEnabled)
                {
                    Vector3 delta = draw.BoundsCenter - cameraPosition;
                    float conservativeEnd = MathF.Sqrt(lodFadeEndSquared) + draw.BoundsRadius;
                    if (delta.LengthSquared > conservativeEnd * conservativeEnd)
                        continue;
                }
                if (!bound) { BindInstanceArray(); bound = true; }
                GL.BindBuffer(BufferTarget.ArrayBuffer, draw.ShapeBuffer);
                ConfigurePackedChunkVertexAttributes();
                GL.BindBuffer(BufferTarget.ArrayBuffer, instances.Buffer);
                GL.VertexAttribPointer(7, 3, VertexAttribPointerType.UnsignedByte, false, InstanceStride, draw.Offset);
                GL.VertexAttribPointer(8, 1, VertexAttribPointerType.UnsignedShort, false, InstanceStride, draw.Offset + 4);
                GL.VertexAttribPointer(9, 2, VertexAttribPointerType.UnsignedByte, true, InstanceStride, draw.Offset + 6);
                GL.DrawElementsInstanced(PrimitiveType.Triangles, draw.IndexCount,
                    DrawElementsType.UnsignedInt, System.IntPtr.Zero, draw.Count);
                Interlocked.Add(ref _lastCustomInstanceCount, draw.Count);
                Interlocked.Increment(ref _lastCustomInstanceBatchCount);
                Interlocked.Add(ref _lastCustomInstanceIndexReferences, (long)draw.IndexCount * draw.Count);
                _lastChunkDrawCalls++;
                _lastTotalDrawCalls++;
            }
        }
        GL.Disable(EnableCap.CullFace);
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
