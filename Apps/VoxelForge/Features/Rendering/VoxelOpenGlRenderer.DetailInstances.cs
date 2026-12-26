using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private const int DetailInstanceStride = 4 * sizeof(float);

    private sealed class DetailShapeMesh { public int Buffer; public int Bytes; public int References; }
    private sealed record DetailDraw(PackedVoxelVertex[] Key, int Vao, int Instances, int Bytes, int Count, int Indices, int FarIndices);

    // Keyed by array reference: one GPU copy per shape, shared by every chunk.
    private readonly Dictionary<PackedVoxelVertex[], DetailShapeMesh> _detailShapes = new();
    private readonly Dictionary<(int X, int Y, int Z), List<DetailDraw>> _chunkDetails = new();

    private void SetChunkDetails((int X, int Y, int Z) key, DetailBatch[] batches)
    {
        RemoveChunkDetails(key);
        if (batches.Length == 0 || !EnsureSharedQuadIndexBuffer()) return;
        var draws = new List<DetailDraw>(batches.Length);
        _chunkDetails[key] = draws;
        foreach (DetailBatch batch in batches)
        {
            int instanceBytes = batch.Instances.Length * sizeof(float);
            bool known = _detailShapes.TryGetValue(batch.Mesh, out DetailShapeMesh? shape);
            int meshBytes = known ? 0 : batch.Mesh.Length * PackedVoxelVertexBuilder.Stride;
            if (MemoryBudget.GpuBytes + instanceBytes + meshBytes > MemoryBudget.GpuLimitBytes)
            {
                // The outer faces still draw; do not retry every frame.
                MemoryBudget.NoteGpuRefusal();
                continue;
            }
            if (!known)
            {
                shape = new DetailShapeMesh { Buffer = GL.GenBuffer(), Bytes = meshBytes };
                GL.BindBuffer(BufferTarget.ArrayBuffer, shape.Buffer);
                GL.BufferData(BufferTarget.ArrayBuffer, meshBytes, batch.Mesh, BufferUsageHint.StaticDraw);
                _detailShapes.Add(batch.Mesh, shape);
                MemoryBudget.AddGpu(meshBytes);
            }
            shape!.References++;

            int vao = GL.GenVertexArray();
            GL.BindVertexArray(vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, shape.Buffer);
            ConfigurePackedChunkVertexAttributes();
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, _chunkEbo);

            int instances = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ArrayBuffer, instances);
            GL.BufferData(BufferTarget.ArrayBuffer, instanceBytes, batch.Instances, BufferUsageHint.StaticDraw);
            GL.EnableVertexAttribArray(7);
            GL.VertexAttribPointer(7, 3, VertexAttribPointerType.Float, false, DetailInstanceStride, 0);
            GL.VertexAttribDivisor(7, 1);
            GL.EnableVertexAttribArray(8);
            GL.VertexAttribPointer(8, 1, VertexAttribPointerType.Float, false, DetailInstanceStride, 3 * sizeof(float));
            GL.VertexAttribDivisor(8, 1);
            GL.BindVertexArray(0);

            MemoryBudget.AddGpu(instanceBytes);
            _lastUploadedBytes += instanceBytes + meshBytes;
            draws.Add(new DetailDraw(batch.Mesh, vao, instances, instanceBytes,
                batch.Instances.Length / 4, batch.Mesh.Length / 4 * 6, CountFarQuads(batch.Mesh) * 6));
        }
        GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
    }

    private void DrawDetailInstances(RenderFrustum frustum, Matrix4 viewProjection,
        Vector3 cameraPosition, float lodFadeEndSquared, bool lodEnabled)
    {
        if (_chunkDetails.Count == 0) return;
        float farStart = MathF.Max(8f, MathF.Sqrt(lodFadeEndSquared) * 0.5f) + 13.8565f;
        foreach (var pair in _chunkDetails)
        {
            var key = pair.Key;
            Vector3 center = new(key.X * 16f + 8f, key.Y * 16f + 8f, key.Z * 16f + 8f);
            if (!_visibility.IsVisible(key.X, key.Y, key.Z) || !frustum.IntersectsSphere(center, 13.8565f)) continue;
            bool far = lodEnabled && (center - cameraPosition).LengthSquared > farStart * farStart;
            Vector3 origin = new((key.X >> 1) * 32f, (key.Y >> 1) * 32f, (key.Z >> 1) * 32f);
            Matrix4 mvp = Matrix4.CreateTranslation(origin) * viewProjection;
            GL.UniformMatrix4(_blockModelViewProjectionLoc, true, ref mvp);
            GL.Uniform3(_blockRegionTranslationLoc, origin.X, origin.Y, origin.Z);
            Array.Fill(_regionLightSlots, ChunkLightSlot(key));
            GL.Uniform1(_blockLightSlotsLoc, 8, _regionLightSlots);
            foreach (DetailDraw draw in pair.Value)
            {
                int indices = far ? draw.FarIndices : draw.Indices;
                if (indices == 0) continue;
                GL.BindVertexArray(draw.Vao);
                GL.DrawElementsInstanced(PrimitiveType.Triangles, indices,
                    DrawElementsType.UnsignedInt, IntPtr.Zero, draw.Count);
                _lastTotalDrawCalls++;
            }
        }
    }

    // Counts the leading quads that cover at least 4 tiny voxels.
    private static int CountFarQuads(PackedVoxelVertex[] mesh)
    {
        const float unitsPerVoxel = ushort.MaxValue / (PackedVoxelVertexBuilder.RegionSize * 16f);
        int quads = 0;
        for (int i = 0; i + 3 < mesh.Length; i += 4)
        {
            PackedVoxelVertex a = mesh[i], b = mesh[i + 2];
            int x = Math.Max(1, (int)MathF.Round(Math.Abs(a.X - b.X) / unitsPerVoxel));
            int y = Math.Max(1, (int)MathF.Round(Math.Abs(a.Y - b.Y) / unitsPerVoxel));
            int z = Math.Max(1, (int)MathF.Round(Math.Abs(a.Z - b.Z) / unitsPerVoxel));
            if (x * y * z < 4) break;
            quads++;
        }
        return quads;
    }

    private void RemoveChunkDetails((int X, int Y, int Z) key)
    {
        if (!_chunkDetails.Remove(key, out List<DetailDraw>? draws)) return;
        foreach (DetailDraw draw in draws)
        {
            GL.DeleteVertexArray(draw.Vao);
            GL.DeleteBuffer(draw.Instances);
            MemoryBudget.AddGpu(-draw.Bytes);
            DetailShapeMesh shape = _detailShapes[draw.Key];
            if (--shape.References > 0) continue;
            GL.DeleteBuffer(shape.Buffer);
            MemoryBudget.AddGpu(-shape.Bytes);
            _detailShapes.Remove(draw.Key);
        }
    }

    private void ClearChunkDetails()
    {
        foreach (var key in new List<(int X, int Y, int Z)>(_chunkDetails.Keys))
            RemoveChunkDetails(key);
    }
}
