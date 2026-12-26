using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    // 14 x 14 slots of 18^3 RG8 texels per box layer; slot 0 is full sun, no block light.
    private readonly SlotTexture _light = new(new GpuSlotGrid(14, 14, 18, 18, 18),
        PixelInternalFormat.Rg8, PixelFormat.Rg, PixelType.UnsignedByte, 2, linear: true);
    private readonly GpuSlotAllocator _lightSlots = new(1, reserved: 1);
    private readonly Dictionary<(int X, int Y, int Z), int> _chunkLightSlots = new();

    /// <summary>Draw chunks hidden behind terrain only when false (used for comparisons).</summary>
    internal static bool CaveCulling = true;
    private readonly ChunkVisibilityGraph _visibility = new();
    private bool _visibilityBoundsValid;
    private long _visibilityBoundsRevision = -1;
    private (int X, int Y, int Z) _occluderMin, _occluderMax;

    private void InitializeLightTexture()
    {
        GrowLight(1);
        var open = new byte[ChunkLightVolume.ByteLength];
        for (int i = 0; i < open.Length; i += 2) open[i] = 255;
        UploadLightSlot(0, open);
    }

    private bool GrowLight(int slots)
    {
        if (!_light.Reserve(slots)) return false;
        _lightSlots.Grow(_light.Capacity);
        return true;
    }

    /// <summary>Stores a chunk's light; returns slot 0 when it needs none or none fits.</summary>
    private int SetChunkLight((int X, int Y, int Z) key, byte[]? light)
    {
        if (light is null)
        {
            RemoveChunkLight(key);
            return 0;
        }
        if (!_chunkLightSlots.TryGetValue(key, out int slot))
        {
            if (!_lightSlots.TryAllocate(out slot))
            {
                if (!GrowLight(_light.Capacity + 1) || !_lightSlots.TryAllocate(out slot)) return 0;
            }
            _chunkLightSlots[key] = slot;
        }
        UploadLightSlot(slot, light);
        return slot;
    }

    private void RemoveChunkLight((int X, int Y, int Z) key)
    {
        if (_chunkLightSlots.Remove(key, out int slot)) _lightSlots.Free(slot);
    }

    private void ClearChunkLight()
    {
        foreach (int slot in _chunkLightSlots.Values) _lightSlots.Free(slot);
        _chunkLightSlots.Clear();
    }

    private void UploadLightSlot(int slot, byte[] light)
    {
        _light.Upload(slot, light);
        _lastUploadedBytes += light.Length;
    }

    private void UpdateCaveVisibility(RenderCameraState camera, double renderDistance, double verticalRenderDistance)
    {
        if (_visibilityBoundsRevision != _visibility.Revision)
        {
            _visibilityBoundsRevision = _visibility.Revision;
            _visibilityBoundsValid = _visibility.TryGetBounds(out _occluderMin, out _occluderMax);
        }
        var eye = ((int)MathF.Floor(camera.Position.X / 16f), (int)MathF.Floor(camera.Position.Y / 16f),
            (int)MathF.Floor(camera.Position.Z / 16f));
        // Only the part of the occluders that can be drawn needs a search.
        int reach = (int)Math.Ceiling(renderDistance / 16.0) + 2;
        int height = (int)Math.Ceiling(verticalRenderDistance / 16.0) + 2;
        var min = (Math.Max(_occluderMin.X, eye.Item1 - reach), Math.Max(_occluderMin.Y, eye.Item2 - height),
            Math.Max(_occluderMin.Z, eye.Item3 - reach));
        var max = (Math.Min(_occluderMax.X, eye.Item1 + reach), Math.Min(_occluderMax.Y, eye.Item2 + height),
            Math.Min(_occluderMax.Z, eye.Item3 + reach));
        bool enabled = CaveCulling && !camera.Orthographic && _visibilityBoundsValid &&
            min.Item1 <= max.Item1 && min.Item2 <= max.Item2 && min.Item3 <= max.Item3;
        _visibility.Update(eye, min, max, enabled);
    }
}
