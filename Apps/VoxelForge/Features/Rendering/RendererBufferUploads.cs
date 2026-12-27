using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private void OrphanAndUploadArrayBuffer(int capacityBytes, int requiredBytes, float[] data)
    {
        if (capacityBytes <= 0 || requiredBytes < 0 || requiredBytes > capacityBytes)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), "Dynamic buffer capacity must cover the upload.");
        if (requiredBytes == 0) return;

        // Replace the backing store before writing. If the GPU is still consuming the
        // previous frame's data, the driver can keep that storage alive instead of
        // forcing BufferSubData to wait for the earlier draw to finish.
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)capacityBytes, IntPtr.Zero, BufferUsageHint.StreamDraw);
        _lastBufferOrphanCount++;
        _lastBufferOrphanedBytes += capacityBytes;
        GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)requiredBytes, data);
    }

    private static void DrainGlErrors()
    {
        for (int i = 0; i < 16 && GL.GetError() != ErrorCode.NoError; i++) { }
    }

    /// <summary>True when the last allocation ran the driver out of memory.</summary>
    private static bool RefusedByDriver()
    {
        if (GL.GetError() != ErrorCode.OutOfMemory) return false;
        MemoryBudget.NoteGpuOutOfMemory();
        System.Diagnostics.Trace.WriteLine($"OpenGL out of memory at {MemoryBudget.GpuBytes >> 20} MB");
        return true;
    }

    private void AccountChunkMeshRemoval(ChunkGpuMesh mesh)
    {
        Interlocked.Decrement(ref _residentChunkMeshCount);
        Interlocked.Add(ref _residentChunkVertexCount, -mesh.VertexCount);
        Interlocked.Add(ref _residentChunkIndexCount, -mesh.IndexCount);
        Interlocked.Add(ref _residentChunkVertexBufferBytes, -mesh.VertexCapacityBytes);
    }

    private void DeleteChunkGpuMesh(ChunkGpuMesh mesh)
    {
        if (mesh.VertexCapacityBytes > 0)
        {
            _chunkVertexRanges.Free(mesh.VertexOffsetBytes, mesh.VertexCapacityBytes);
            _vertexFrees++;
        }
        AccountChunkMeshRemoval(mesh);
    }

    private long GetRequiredSharedBufferGrowthBytes(int requiredBytes)
    {
        if (_chunkVertexRanges.CanAllocate(requiredBytes)) return 0;
        return (long)NextSharedChunkBufferCapacity(checked(_chunkVertexBufferCapacityBytes + requiredBytes)) - _chunkVertexBufferCapacityBytes;
    }

    private bool TryAllocateChunkRange(int requiredBytes, out int offset)
    {
        if (_chunkVertexRanges.TryAllocate(requiredBytes, out offset)) return true;
        int requestedCapacity = NextSharedChunkBufferCapacity(checked(_chunkVertexBufferCapacityBytes + requiredBytes));
        if (requestedCapacity <= _chunkVertexBufferCapacityBytes || !EnsureChunkBufferCapacity(requestedCapacity))
        { offset = -1; return false; }
        _chunkVertexRanges.Grow(requestedCapacity);
        return _chunkVertexRanges.TryAllocate(requiredBytes, out offset);
    }

    private int NextSharedChunkBufferCapacity(int requiredBytes)
    {
        int capacity = 8 * 1024 * 1024;
        while (capacity < requiredBytes && capacity <= int.MaxValue / 2) capacity = checked(capacity * 2);
        capacity = Math.Max(requiredBytes, capacity);
        // If doubling would pass the GPU budget, use what is left instead of
        // refusing the upload, which left whole chunks invisible.
        long largestFit = _chunkVertexBufferCapacityBytes +
            MemoryBudget.GpuLimitBytes - MemoryBudget.GpuBytes;
        largestFit -= largestFit % (1024 * 1024);
        if (capacity > largestFit && largestFit >= requiredBytes) capacity = (int)largestFit;
        return capacity;
    }

    private bool EnsureChunkBufferCapacity(int requestedCapacity)
    {
        if (requestedCapacity <= _chunkVertexBufferCapacityBytes) return true;
        int nextCapacity = requestedCapacity;
        long additionalBytes = (long)nextCapacity - _chunkVertexBufferCapacityBytes;
        if (MemoryBudget.GpuBytes + additionalBytes > MemoryBudget.GpuLimitBytes) return false;
        if (_chunkVao == 0) _chunkVao = GL.GenVertexArray();
        int previousBuffer = _chunkVbo, replacementBuffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, replacementBuffer);
        DrainGlErrors();
        GL.BufferData(BufferTarget.CopyWriteBuffer, (IntPtr)nextCapacity, IntPtr.Zero, BufferUsageHint.DynamicDraw);
        if (RefusedByDriver())
        {
            GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
            GL.DeleteBuffer(replacementBuffer);
            return false;
        }
        if (previousBuffer != 0)
        {
            GL.BindBuffer(BufferTarget.CopyReadBuffer, previousBuffer);
            bool hasRange = false;
            int rangeStart = 0, rangeEnd = 0;
            foreach (KeyValuePair<int, int> range in _chunkVertexRanges.AllocatedRanges)
            {
                int end = checked(range.Key + range.Value);
                if (!hasRange) { rangeStart = range.Key; rangeEnd = end; hasRange = true; }
                else if (range.Key <= rangeEnd) rangeEnd = Math.Max(rangeEnd, end);
                else
                {
                    GL.CopyBufferSubData(BufferTarget.CopyReadBuffer, BufferTarget.CopyWriteBuffer,
                        (IntPtr)rangeStart, (IntPtr)rangeStart, (IntPtr)(rangeEnd - rangeStart));
                    rangeStart = range.Key; rangeEnd = end;
                }
            }
            if (hasRange)
                GL.CopyBufferSubData(BufferTarget.CopyReadBuffer, BufferTarget.CopyWriteBuffer,
                    (IntPtr)rangeStart, (IntPtr)rangeStart, (IntPtr)(rangeEnd - rangeStart));
        }
        GL.BindVertexArray(_chunkVao);
        _chunkVbo = replacementBuffer;
        _chunkVertexBufferCapacityBytes = nextCapacity;
        GL.BindBuffer(BufferTarget.ArrayBuffer, _chunkVbo);
        ConfigurePackedChunkVertexAttributes();
        GL.BindVertexArray(0);
        if (previousBuffer != 0) GL.DeleteBuffer(previousBuffer);
        GL.BindBuffer(BufferTarget.CopyReadBuffer, 0);
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
        MemoryBudget.AddGpu(additionalBytes);
        return true;
    }

    /// <summary>With no live range left, returns the vertex buffer to its starting size.</summary>
    private void ShrinkChunkBuffer()
    {
        const int starting = 8 * 1024 * 1024;
        if (_chunkVertexBufferCapacityBytes <= starting || _chunkVertexRanges.AllocatedRanges.Any()) return;
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, _chunkVbo);
        DrainGlErrors();
        GL.BufferData(BufferTarget.CopyWriteBuffer, (IntPtr)starting, IntPtr.Zero, BufferUsageHint.DynamicDraw);
        bool refused = RefusedByDriver();
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
        if (refused) return;
        MemoryBudget.AddGpu(starting - (long)_chunkVertexBufferCapacityBytes);
        _chunkVertexBufferCapacityBytes = starting;
        _chunkVertexRanges.Reset(starting);
    }

    private bool EnsureSharedQuadIndexBuffer()
    {
        if (_chunkEbo != 0) return true;
        int indexCount = checked(IndexedChunkMeshBuilder.MaxQuadsPerChunk * 6);
        int bytes = checked(indexCount * sizeof(uint));
        if (MemoryBudget.GpuBytes + bytes > MemoryBudget.GpuLimitBytes) return false;
        var indices = new uint[indexCount];
        for (int i = 0; i < indexCount; i++) indices[i] = IndexedChunkMeshBuilder.GetSharedQuadIndex(i);
        if (_chunkVao == 0) _chunkVao = GL.GenVertexArray();
        _chunkEbo = GL.GenBuffer();
        GL.BindVertexArray(_chunkVao);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _chunkEbo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)bytes, indices, BufferUsageHint.StaticDraw);
        GL.BindVertexArray(0);
        _chunkIndexBufferCapacityBytes = bytes;
        Interlocked.Exchange(ref _residentChunkIndexBufferBytes, bytes);
        MemoryBudget.AddGpu(bytes);
        return true;
    }

    private void ConfigurePackedChunkVertexAttributes()
    {
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.UnsignedShort, true, BytesPerVertex, IntPtr.Zero);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 1, VertexAttribPointerType.UnsignedByte, false, BytesPerVertex, (IntPtr)6);
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 2, VertexAttribPointerType.UnsignedShort, true, BytesPerVertex, (IntPtr)8);
        GL.EnableVertexAttribArray(3);
        GL.VertexAttribPointer(3, 1, VertexAttribPointerType.UnsignedShort, false, BytesPerVertex, (IntPtr)12);
        GL.EnableVertexAttribArray(4);
        GL.VertexAttribPointer(4, 1, VertexAttribPointerType.UnsignedByte, true, BytesPerVertex, (IntPtr)14);
        GL.EnableVertexAttribArray(5);
        GL.VertexAttribPointer(5, 1, VertexAttribPointerType.UnsignedByte, true, BytesPerVertex, (IntPtr)15);
        GL.EnableVertexAttribArray(6);
        GL.VertexAttribPointer(6, 1, VertexAttribPointerType.UnsignedByte, true, BytesPerVertex, (IntPtr)7);
    }

    private unsafe bool UploadPackedChunkVertices(int byteOffset, PackedVoxelVertex[] vertices,
        (int X, int Y, int Z) key)
    {
        // Attribute any GL error to this upload, not to unrelated work earlier in the frame.
        DrainGlErrors();
        fixed (PackedVoxelVertex* data = vertices)
            GL.BufferSubData(BufferTarget.ArrayBuffer, (IntPtr)byteOffset,
                (IntPtr)(vertices.Length * BytesPerVertex), (IntPtr)data);

        ErrorCode firstError = ErrorCode.NoError;
        for (int i = 0; i < 16; i++)
        {
            ErrorCode error = GL.GetError();
            if (error == ErrorCode.NoError) break;
            if (firstError == ErrorCode.NoError) firstError = error;
        }
        if (firstError == ErrorCode.NoError) return true;
        _chunkVertexUploadFailed = true;
        if (firstError == ErrorCode.OutOfMemory) MemoryBudget.NoteGpuOutOfMemory();
        System.Diagnostics.Trace.WriteLine(
            $"Chunk vertex upload failed at ({key.X}, {key.Y}, {key.Z}): OpenGL {firstError}; " +
            $"{vertices.Length * BytesPerVertex} bytes.");
        return false;
    }

    private void RequeueChunkUpload((int X, int Y, int Z) key, IndexedChunkMesh mesh)
    {
        lock (_commandSync)
        {
            if (!_clearChunksPending && !_pendingChunkRemovals.Contains(key) && !_pendingChunkUploads.ContainsKey(key))
                _pendingChunkUploads[key] = mesh;
            Volatile.Write(ref _pendingGpuWork, HasPendingGpuCommands_NoLock() ? 1 : 0);
        }
    }

    // The per-frame time cap bounds the stall; these only bound the batch.
    private int GetChunkUploadBudget() => IsSoftwareRenderer ? 1 : MaxChunkUploadsPerFrame;

    private long GetChunkUploadByteBudget() => IsSoftwareRenderer ? 512L * 1024L : MaxChunkUploadBytesPerFrame;

    private void OrphanAndUploadElementBuffer(int capacityBytes, int requiredBytes, uint[] data)
    {
        if (capacityBytes <= 0 || requiredBytes < 0 || requiredBytes > capacityBytes)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), "Element buffer capacity must cover the upload.");
        if (requiredBytes == 0) return;
        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)capacityBytes, IntPtr.Zero, BufferUsageHint.StreamDraw);
        _lastBufferOrphanCount++;
        _lastBufferOrphanedBytes += capacityBytes;
        GL.BufferSubData(BufferTarget.ElementArrayBuffer, IntPtr.Zero, (IntPtr)requiredBytes, data);
    }

}
