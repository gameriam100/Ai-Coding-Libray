using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    // 14 x 14 slots of 18^3 RG8 texels per box layer; slot 0 is full sun, no block light.
    private static readonly GpuSlotGrid LightGrid = new(14, 14, 18, 18, 18);
    private const int LightWidth = 14 * 18;
    private const long LightLayerBytes = (long)LightWidth * LightWidth * 18 * 2;
    private readonly GpuSlotAllocator _lightSlots = new(1, reserved: 1);
    private readonly Dictionary<(int X, int Y, int Z), int> _chunkLightSlots = new();
    private int _lightTexture;
    private int _lightLayers;

    /// <summary>Draw chunks hidden behind terrain only when false (used for comparisons).</summary>
    internal static bool CaveCulling = true;
    private readonly ChunkVisibilityGraph _visibility = new();
    private bool _visibilityBoundsValid;
    private long _visibilityBoundsRevision = -1;
    private (int X, int Y, int Z) _occluderMin, _occluderMax;

    private void InitializeLightTexture()
    {
        GrowLightTexture(1);
        var open = new byte[ChunkLightVolume.ByteLength];
        for (int i = 0; i < open.Length; i += 2) open[i] = 255;
        UploadLightSlot(0, open);
    }

    private int ChunkLightSlot((int X, int Y, int Z) key) => _chunkLightSlots.GetValueOrDefault(key);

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
                if (!GrowLightTexture(_lightLayers * 2) || !_lightSlots.TryAllocate(out slot)) return 0;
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
        (int x, int y, int z) = LightGrid.Origin(slot);
        GL.ActiveTexture(TextureUnit.Texture2);
        GL.BindTexture(TextureTarget.Texture3D, _lightTexture);
        GL.TexSubImage3D(TextureTarget.Texture3D, 0, x, y, z, 18, 18, 18,
            PixelFormat.Rg, PixelType.UnsignedByte, light);
        GL.ActiveTexture(TextureUnit.Texture0);
        _lastUploadedBytes += light.Length;
    }

    private bool GrowLightTexture(int layers)
    {
        GL.GetInteger((GetPName)0x8073, out int maximumEdge); // GL_MAX_3D_TEXTURE_SIZE
        layers = Math.Min(layers, Math.Max(1, maximumEdge / 18));
        long added = (layers - _lightLayers) * LightLayerBytes;
        if (added <= 0) return false;
        if (_lightLayers > 0 && MemoryBudget.GpuBytes + added > MemoryBudget.GpuLimitBytes)
        {
            MemoryBudget.NoteGpuRefusal(added);
            return false;
        }

        int texture = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture2);
        GL.BindTexture(TextureTarget.Texture3D, texture);
        GL.TexImage3D(TextureTarget.Texture3D, 0, PixelInternalFormat.Rg8, LightWidth, LightWidth, layers * 18, 0,
            PixelFormat.Rg, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMaxLevel, 0);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
        if (_lightTexture != 0)
        {
            // Copy inside the GPU through a buffer; GL 3.3 has no texture-to-texture copy.
            int buffer = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.PixelPackBuffer, buffer);
            GL.BufferData(BufferTarget.PixelPackBuffer, (IntPtr)(_lightLayers * LightLayerBytes), IntPtr.Zero,
                BufferUsageHint.StreamCopy);
            GL.BindTexture(TextureTarget.Texture3D, _lightTexture);
            GL.GetTexImage(TextureTarget.Texture3D, 0, PixelFormat.Rg, PixelType.UnsignedByte, IntPtr.Zero);
            GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
            GL.BindBuffer(BufferTarget.PixelUnpackBuffer, buffer);
            GL.BindTexture(TextureTarget.Texture3D, texture);
            GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0, LightWidth, LightWidth, _lightLayers * 18,
                PixelFormat.Rg, PixelType.UnsignedByte, IntPtr.Zero);
            GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
            GL.DeleteBuffer(buffer);
            GL.DeleteTexture(_lightTexture);
        }
        GL.ActiveTexture(TextureUnit.Texture0);
        _lightTexture = texture;
        _lightLayers = layers;
        _lightSlots.Grow(layers * LightGrid.SlotsPerLayer);
        MemoryBudget.AddGpu(added);
        return true;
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
