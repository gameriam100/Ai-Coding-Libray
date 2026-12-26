using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private const int AtlasMipLevels = 5; // 16, 8, 4, 2, 1
    private const int AtlasTexelsPerLayer = 256 + 64 + 16 + 4 + 1;
    private const TextureParameterName MaxAnisotropy = (TextureParameterName)0x84FE;
    private byte[][] _atlasSources = Array.Empty<byte[]>();
    private int _atlasCapacity;
    public int MaximumArrayTextureLayers { get; private set; }

    /// <summary>
    /// Uploads only the layers that changed. A larger texture is filled completely
    /// before the old one is deleted.
    /// </summary>
    private void UploadAtlas(byte[][] layers)
    {
        int maxLayers = MaximumArrayTextureLayers > 0 ? MaximumArrayTextureLayers : 256;
        int count = Math.Min(layers.Length, maxLayers);
        if (count > _atlasCapacity)
        {
            // Spare room so that one new block does not reallocate the atlas.
            int capacity = 64;
            while (capacity < count + 16) capacity *= 2;
            capacity = Math.Min(capacity, maxLayers);
            int texture = GL.GenTexture();
            DrainGlErrors();
            GL.BindTexture(TextureTarget.Texture2DArray, texture);
            for (int level = 0, size = TextureSize; level < AtlasMipLevels; level++, size >>= 1)
                GL.TexImage3D(TextureTarget.Texture2DArray, level, PixelInternalFormat.Rgba8,
                    size, size, capacity, 0, PixelFormat.Bgra, PixelType.UnsignedByte, IntPtr.Zero);
            if (RefusedByDriver())
            {
                // Keep drawing with the old atlas; new blocks look wrong rather than crash.
                GL.DeleteTexture(texture);
                GL.BindTexture(TextureTarget.Texture2DArray, 0);
                return;
            }
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            SetAtlasFilter(_atlasNearestFilter, _atlasSmoothFar);
            for (int i = 0; i < count; i++) UploadAtlasLayer(i, layers[i]);
            if (_atlasTexture != 0) GL.DeleteTexture(_atlasTexture);
            _atlasTexture = texture;
            MemoryBudget.AddGpu((long)(capacity - _atlasCapacity) * AtlasTexelsPerLayer * 4);
            _atlasCapacity = capacity;
        }
        else
        {
            GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
            for (int i = 0; i < count; i++)
                if (i >= _atlasSources.Length || (!ReferenceEquals(_atlasSources[i], layers[i]) &&
                    !layers[i].AsSpan().SequenceEqual(_atlasSources[i])))
                    UploadAtlasLayer(i, layers[i]);
        }
        _atlasSources = layers.Length == count ? layers : layers[..count];
        _atlasLayers = count;
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    private void UploadAtlasLayer(int layer, byte[] pixels)
    {
        byte[] current = pixels;
        for (int level = 0, size = TextureSize; level < AtlasMipLevels; level++, size >>= 1)
        {
            if (level > 0) current = HalveTile(current, size);
            GL.TexSubImage3D(TextureTarget.Texture2DArray, level, 0, 0, layer, size, size, 1,
                PixelFormat.Bgra, PixelType.UnsignedByte, current);
            _lastUploadedBytes += current.Length;
        }
    }

    private static byte[] HalveTile(byte[] source, int size)
    {
        var result = new byte[size * size * 4];
        int row = size * 2 * 4;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        for (int c = 0; c < 4; c++)
        {
            int from = y * 2 * row + x * 8 + c;
            result[(y * size + x) * 4 + c] = (byte)((source[from] + source[from + 4] +
                source[from + row] + source[from + row + 4] + 2) / 4);
        }
        return result;
    }

    // As 1.6: only the 16x16 level is sampled, so patterns stay at any distance.
    // Smoothing far textures brings back the mip levels and anisotropic filtering.
    private static void SetAtlasFilter(bool nearest, bool smoothFar)
    {
        const TextureTarget target = TextureTarget.Texture2DArray;
        TextureMinFilter minimum = smoothFar
            ? nearest ? TextureMinFilter.NearestMipmapLinear : TextureMinFilter.LinearMipmapLinear
            : nearest ? TextureMinFilter.Nearest : TextureMinFilter.Linear;
        GL.TexParameter(target, TextureParameterName.TextureMaxLevel, smoothFar ? AtlasMipLevels - 1 : 0);
        GL.TexParameter(target, TextureParameterName.TextureMinFilter, (int)minimum);
        GL.TexParameter(target, TextureParameterName.TextureMagFilter,
            (int)(nearest ? TextureMagFilter.Nearest : TextureMagFilter.Linear));
        // Optional extension: an unsupported query leaves 0 and an error flag.
        GL.GetFloat((GetPName)0x84FF, out float maximum);
        if (GL.GetError() == ErrorCode.NoError && maximum > 1f)
            GL.TexParameter(target, MaxAnisotropy, smoothFar ? Math.Min(8f, maximum) : 1f);
    }
}
