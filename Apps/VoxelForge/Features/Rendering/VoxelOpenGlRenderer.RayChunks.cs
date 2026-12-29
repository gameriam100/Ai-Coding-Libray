using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

/// <summary>
/// Pooled GPU storage of the ray chunks. Shapes are shared by content and reference
/// counted; each chunk owns one 16^3 cell slot.
/// </summary>
internal sealed partial class VoxelOpenGlRenderer
{
    // Cells hold shape slot + 1 in 16 bits, so at most 15 layers of 4096 shapes.
    private readonly SlotTexture _shapeBits = new(new GpuSlotGrid(64, 64, 4, 4, 2),
        PixelInternalFormat.Rgba32ui, PixelFormat.RgbaInteger, PixelType.UnsignedInt, 16, maximumLayers: 15);
    private readonly SlotTexture _shapeMeta = new(new GpuSlotGrid(64, 64, 1, 1, 1),
        PixelInternalFormat.Rgba32ui, PixelFormat.RgbaInteger, PixelType.UnsignedInt, 16, maximumLayers: 15);
    private readonly SlotTexture _shapeMaterials = new(new GpuSlotGrid(16, 16, 16, 16, 16),
        PixelInternalFormat.R16ui, PixelFormat.RedInteger, PixelType.UnsignedShort, 2);
    private readonly SlotTexture _cells = new(new GpuSlotGrid(16, 8, 16, 16, 16),
        PixelInternalFormat.R32ui, PixelFormat.RedInteger, PixelType.UnsignedInt, 4);
    private GpuSlotPool<string> _shapeSlots = new(0);
    private GpuSlotAllocator _materialSlots = new(0);
    private GpuSlotAllocator _cellSlots = new(0);
    private readonly Dictionary<int, int> _shapeMaterialSlots = new();
    private readonly Dictionary<(int X, int Y, int Z), RayChunkGpu> _rayChunks = new();

    private sealed record RayChunkGpu(RayChunkVolume Volume, int CellSlot);

    public int RayVoxelGpuShapeCount => _shapeSlots.UsedCount;
    public int RayVoxelGpuChunkCount => _rayChunks.Count;
    public long RayVoxelGpuTextureBytes => _shapeBits.Bytes + _shapeMeta.Bytes + _shapeMaterials.Bytes + _cells.Bytes;

    // Reserved at start so the textures rarely grow (and get copied) during play.
    private const int StartingRayChunks = 1024, StartingMaterialShapes = 1024;

    /// <summary>Room for a typical view; one layer each when the driver refuses that.</summary>
    private void ReserveStartingRayPools()
    {
        ReserveShapes(1, out _);
        if (!ReserveMaterials(StartingMaterialShapes, out _)) ReserveMaterials(1, out _);
        if (!_cells.Reserve(StartingRayChunks)) _cells.Reserve(1);
        _cellSlots.Grow(_cells.Capacity);
    }

    /// <summary>
    /// Gives a cleared world's pool memory back: pools only grow, and a heavy world's
    /// empty pools would keep the next one from fitting the GPU budget.
    /// </summary>
    private void ShrinkGpuPools()
    {
        _shapeBits.Delete();
        _shapeMeta.Delete();
        _shapeMaterials.Delete();
        _cells.Delete();
        _shapeSlots = new(0);
        _materialSlots = new(0);
        _cellSlots = new(0);
        _shapeMaterialSlots.Clear();
        ReserveStartingRayPools();
        _light.Delete();
        _lightSlots = new(1, reserved: 1);
        InitializeLightTexture();
        ShrinkChunkBuffer();
    }

    private bool ReserveShapes(int slots, out bool driverFailure)
    {
        driverFailure = false;
        if (!_shapeBits.Reserve(slots))
        {
            driverFailure = _shapeBits.LastReserveFailedByDriver;
            return false;
        }
        if (!_shapeMeta.Reserve(slots))
        {
            driverFailure = _shapeMeta.LastReserveFailedByDriver;
            return false;
        }
        _shapeSlots.Grow(Math.Min(_shapeBits.Capacity, _shapeMeta.Capacity));
        return true;
    }

    private bool ReserveMaterials(int slots, out bool driverFailure)
    {
        driverFailure = false;
        if (!_shapeMaterials.Reserve(slots))
        {
            driverFailure = _shapeMaterials.LastReserveFailedByDriver;
            return false;
        }
        _materialSlots.Grow(_shapeMaterials.Capacity);
        return true;
    }

    /// <summary>
    /// Puts a chunk's shapes and cells into free slots. Nothing is taken when it does
    /// not all fit.
    /// </summary>
    private bool TryUploadRayChunk((int X, int Y, int Z) key, RayChunkVolume volume,
        out RayChunkGpu? chunk, out GpuShortage shortage)
    {
        chunk = null;
        shortage = GpuShortage.Shapes;
        RayShapeData[] shapes = volume.Shapes;
        var keys = new string[shapes.Length];
        int missing = 0, missingMaterials = 0;
        for (int i = 0; i < shapes.Length; i++)
        {
            keys[i] = shapes[i].ContentKey;
            if (_shapeSlots.References(keys[i]) != 0) continue;
            missing++;
            if (shapes[i].HasMaterials) missingMaterials++;
        }
        if (missing > _shapeSlots.FreeCount &&
            !ReserveShapes(_shapeSlots.UsedCount + missing, out bool shapeDriverFailure))
        {
            if (shapeDriverFailure)
            {
                _chunkGpuUploadFailed = true;
                ChunkLifecycleRecorder.Record("ray-texture-growth-failed", key,
                    missing, 0, "texture=shape-bits-or-meta");
            }
            return false;
        }
        shortage = GpuShortage.Materials;
        if (missingMaterials > _materialSlots.FreeCount &&
            !ReserveMaterials(_materialSlots.UsedCount + missingMaterials, out bool materialDriverFailure))
        {
            if (materialDriverFailure)
            {
                _chunkGpuUploadFailed = true;
                ChunkLifecycleRecorder.Record("ray-texture-growth-failed", key,
                    missingMaterials, 0, "texture=shape-materials");
            }
            return false;
        }
        shortage = GpuShortage.Ray;
        if (_cellSlots.FreeCount == 0)
        {
            if (!_cells.Reserve(_cellSlots.UsedCount + 1))
            {
                if (_cells.LastReserveFailedByDriver)
                {
                    _chunkGpuUploadFailed = true;
                    ChunkLifecycleRecorder.Record("ray-texture-growth-failed", key,
                        _cellSlots.UsedCount + 1, 0, "texture=cells");
                }
                return false;
            }
            _cellSlots.Grow(_cells.Capacity);
        }

        var slots = new int[shapes.Length];
        var added = new List<int>();
        shortage = GpuShortage.Shapes;
        if (!_shapeSlots.TryAcquireAll(keys, slots, added)) return false;
        foreach (int index in added)
        {
            RayShapeData shape = shapes[index];
            int slot = slots[index], material = 0;
            if (shape.HasMaterials)
            {
                if (!_materialSlots.TryAllocate(out int materialSlot))
                {
                    shortage = GpuShortage.Materials;
                    ReleaseAcquiredRayShapes(keys);
                    return false;
                }
                _shapeMaterialSlots[slot] = materialSlot;
                if (!_shapeMaterials.Upload(materialSlot, shape.Materials.ToArray()))
                {
                    _chunkGpuUploadFailed = true;
                    ChunkLifecycleRecorder.Record("ray-texture-upload-failed", key,
                        slot, materialSlot, "texture=materials");
                    ReleaseAcquiredRayShapes(keys);
                    return false;
                }
                material = materialSlot + 1;
                _lastUploadedBytes += RayShapeData.VoxelCount * 2;
            }
            if (!_shapeBits.Upload(slot, shape.Bits.ToArray()))
            {
                _chunkGpuUploadFailed = true;
                ChunkLifecycleRecorder.Record("ray-texture-upload-failed", key,
                    slot, 0, "texture=shape-bits");
                ReleaseAcquiredRayShapes(keys);
                return false;
            }
            if (!_shapeMeta.Upload(slot, new[]
            {
                (uint)shape.CoarseMask, (uint)(shape.CoarseMask >> 32), shape.PackedBounds, (uint)material
            }))
            {
                _chunkGpuUploadFailed = true;
                ChunkLifecycleRecorder.Record("ray-texture-upload-failed", key,
                    slot, 0, "texture=shape-meta");
                ReleaseAcquiredRayShapes(keys);
                return false;
            }
            _lastUploadedBytes += RayShapeData.WordCount * 4 + 16;
        }

        var cells = (uint[])volume.Cells.Clone();
        for (int i = 0; i < cells.Length; i++)
        {
            uint local = cells[i] & 0xFFFF;
            if (local != 0 && local != RayChunkVolume.StopMarker)
                cells[i] = (cells[i] & 0xFFFF0000u) | (uint)(slots[local - 1] + 1);
        }
        if (!_cellSlots.TryAllocate(out int cellSlot))
        {
            shortage = GpuShortage.Ray;
            ReleaseAcquiredRayShapes(keys);
            return false;
        }
        if (!_cells.Upload(cellSlot, cells))
        {
            _cellSlots.Free(cellSlot);
            _chunkGpuUploadFailed = true;
            ChunkLifecycleRecorder.Record("ray-texture-upload-failed", key,
                cellSlot, 0, "texture=cells");
            ReleaseAcquiredRayShapes(keys);
            return false;
        }
        _lastUploadedBytes += cells.Length * 4;
        chunk = new RayChunkGpu(volume, cellSlot);
        return true;
    }

    private void ReleaseAcquiredRayShapes(string[] keys)
    {
        // TryAcquireAll increments references for every key, including slots already
        // shared by resident chunks. A failed upload must roll back every increment;
        // only final releases may return the slot and its material allocation.
        _shapeSlots.ReleaseAll(keys, slot =>
        {
            if (_shapeMaterialSlots.Remove(slot, out int material))
                _materialSlots.Free(material);
        });
    }

    private void ReleaseRayChunk(RayChunkGpu? chunk)
    {
        if (chunk is null) return;
        _cellSlots.Free(chunk.CellSlot);
        foreach (RayShapeData shape in chunk.Volume.Shapes)
        {
            _shapeSlots.TryGetSlot(shape.ContentKey, out int slot);
            if (_shapeSlots.Release(shape.ContentKey) && _shapeMaterialSlots.Remove(slot, out int material))
                _materialSlots.Free(material);
        }
    }

    /// <summary>Replaces a chunk's ray data with already uploaded slots (or none).</summary>
    private void CommitRayChunk((int X, int Y, int Z) key, RayChunkGpu? chunk)
    {
        RemoveRayChunk(key);
        if (chunk is not null) _rayChunks[key] = chunk;
    }

    private void RemoveRayChunk((int X, int Y, int Z) key)
    {
        if (_rayChunks.Remove(key, out RayChunkGpu? previous)) ReleaseRayChunk(previous);
    }

    private void ClearRayChunks()
    {
        foreach (RayChunkGpu chunk in _rayChunks.Values) ReleaseRayChunk(chunk);
        _rayChunks.Clear();
    }
}
