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
    /// Builds a complete replacement in a temporary texture. The live atlas is never
    /// modified in place, so an allocation or upload failure leaves existing meshes
    /// sampling the previous, internally consistent texture array.
    /// </summary>
    private bool UploadAtlas(byte[][] layers)
    {
        int maxLayers = MaximumArrayTextureLayers > 0 ? MaximumArrayTextureLayers : 256;
        int count = Math.Min(layers.Length, maxLayers);
        if (count <= 0) return false;

        int capacity = _atlasCapacity > 0 ? Math.Min(_atlasCapacity, maxLayers) : Math.Min(64, maxLayers);
        if (capacity < count)
        {
            while (capacity < count + 16 && capacity < maxLayers)
                capacity = Math.Min(maxLayers, checked(capacity * 2));
            capacity = Math.Max(capacity, count);
        }

        long replacementBytes = checked((long)capacity * AtlasTexelsPerLayer * 4);
        if (!MemoryBudget.TryReserveGpu(replacementBytes))
        {
            System.Diagnostics.Trace.WriteLine(
                $"Texture atlas replacement deferred: temporary copy needs {replacementBytes >> 20:N0} MB; " +
                $"GPU budget has {Math.Max(0, MemoryBudget.GpuLimitBytes - MemoryBudget.GpuBytes) >> 20:N0} MB available.");
            return false;
        }

        int replacement = 0;
        bool committed = false;
        bool outOfMemory = false;
        try
        {
            DrainGlErrors();
            replacement = GL.GenTexture();
            if (replacement == 0)
            {
                AtlasHasGlErrors(out outOfMemory);
                return false;
            }

            GL.BindTexture(TextureTarget.Texture2DArray, replacement);
            for (int level = 0, size = TextureSize; level < AtlasMipLevels; level++, size >>= 1)
                GL.TexImage3D(TextureTarget.Texture2DArray, level, PixelInternalFormat.Rgba8,
                    size, size, capacity, 0, PixelFormat.Bgra, PixelType.UnsignedByte, IntPtr.Zero);
            if (AtlasHasGlErrors(out bool allocationOom))
            {
                outOfMemory |= allocationOom;
                return false;
            }

            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            SetAtlasFilter(_atlasNearestFilter, _atlasSmoothFar);
            for (int i = 0; i < count; i++) UploadAtlasLayer(i, layers[i]);
            if (AtlasHasGlErrors(out bool uploadOom))
            {
                outOfMemory |= uploadOom;
                return false;
            }

            int previousTexture = _atlasTexture;
            int previousCapacity = _atlasCapacity;
            byte[][] committedSources = layers.Length == count ? layers : layers[..count];
            GL.BindTexture(TextureTarget.Texture2DArray, replacement);
            _atlasTexture = replacement;
            _atlasCapacity = capacity;
            _atlasSources = committedSources;
            _atlasLayers = count;
            replacement = 0; // Ownership transferred to the renderer.
            if (previousTexture != 0)
            {
                try { GL.DeleteTexture(previousTexture); }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.WriteLine($"Old atlas texture cleanup failed: {exception}");
                }
            }
            MemoryBudget.AddGpu(-((long)previousCapacity * AtlasTexelsPerLayer * 4));
            committed = true;
            return true;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"Texture atlas replacement failed: {exception}");
            return false;
        }
        finally
        {
            if (replacement != 0)
            {
                try { GL.DeleteTexture(replacement); } catch { }
            }
            if (!committed) MemoryBudget.AddGpu(-replacementBytes);
            if (outOfMemory) MemoryBudget.NoteGpuOutOfMemory();
            GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
        }
    }

    private static bool AtlasHasGlErrors(out bool outOfMemory)
    {
        bool failed = false;
        outOfMemory = false;
        for (int i = 0; i < 16; i++)
        {
            ErrorCode error = GL.GetError();
            if (error == ErrorCode.NoError) break;
            failed = true;
            if (error == ErrorCode.OutOfMemory) outOfMemory = true;
            System.Diagnostics.Trace.WriteLine($"Texture atlas GL error: {error}");
        }
        return failed;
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
