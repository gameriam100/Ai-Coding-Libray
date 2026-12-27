using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    /// <summary>
    /// A 3D texture of equal boxes ("slots") that grows by whole layers of boxes. Contents
    /// move to the larger texture inside the GPU; growth is charged to the GPU budget.
    /// </summary>
    private sealed class SlotTexture(GpuSlotGrid grid, PixelInternalFormat internalFormat,
        PixelFormat format, PixelType type, int bytesPerTexel, bool linear = false, int maximumLayers = int.MaxValue)
    {
        public int Texture { get; private set; }
        public int Layers { get; private set; }
        public int Capacity => Layers * grid.SlotsPerLayer;
        public int Width => grid.Columns * grid.SizeX;
        public int Height => grid.Rows * grid.SizeY;
        public int Depth => Layers * grid.SizeZ;
        public long Bytes => Layers * LayerBytes;
        public long LayerBytes => (long)Width * Height * grid.SizeZ * bytesPerTexel;
        public int SlotsPerLayer => grid.SlotsPerLayer;
        // Known from the first growth on; every pool is reserved at the start.
        private int _layerLimit;
        public int SpareLayers => Math.Max(0, _layerLimit - Layers);

        /// <summary>Makes room for at least <paramref name="slots"/> slots; false at a limit.</summary>
        public bool Reserve(int slots)
        {
            if (slots <= Capacity) return true;
            GL.GetInteger((GetPName)0x8073, out int maximumEdge); // GL_MAX_3D_TEXTURE_SIZE
            int limit = _layerLimit = Math.Min(maximumLayers, Math.Max(1, maximumEdge / grid.SizeZ));
            int needed = (slots + grid.SlotsPerLayer - 1) / grid.SlotsPerLayer;
            if (needed > limit) return false;
            int layers = Math.Min(limit, Math.Max(needed, Layers * 2));
            // Doubling is a preference; the exact size may still fit the budget.
            if (Layers > 0 && MemoryBudget.GpuBytes + (layers - Layers) * LayerBytes > MemoryBudget.GpuLimitBytes)
                layers = needed;
            long added = (layers - Layers) * LayerBytes;
            if (Layers > 0 && MemoryBudget.GpuBytes + added > MemoryBudget.GpuLimitBytes)
            {
                MemoryBudget.NoteGpuRefusal(added);
                return false;
            }

            int texture = GL.GenTexture();
            DrainGlErrors();
            GL.ActiveTexture(TextureUnit.Texture7);
            GL.BindTexture(TextureTarget.Texture3D, texture);
            GL.TexImage3D(TextureTarget.Texture3D, 0, internalFormat, Width, Height, layers * grid.SizeZ, 0,
                format, type, IntPtr.Zero);
            if (RefusedByDriver())
            {
                GL.DeleteTexture(texture);
                GL.ActiveTexture(TextureUnit.Texture0);
                return false;
            }
            int filter = (int)(linear ? All.Linear : All.Nearest);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, filter);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, filter);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMaxLevel, 0);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
            if (Texture != 0)
            {
                // GL 3.3 has no texture-to-texture copy.
                int buffer = GL.GenBuffer();
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.PixelPackBuffer, buffer);
                GL.BufferData(BufferTarget.PixelPackBuffer, (IntPtr)Bytes, IntPtr.Zero, BufferUsageHint.StreamCopy);
                bool refused = RefusedByDriver();
                if (!refused)
                {
                    GL.BindTexture(TextureTarget.Texture3D, Texture);
                    GL.GetTexImage(TextureTarget.Texture3D, 0, format, type, IntPtr.Zero);
                    GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
                    GL.BindBuffer(BufferTarget.PixelUnpackBuffer, buffer);
                    GL.BindTexture(TextureTarget.Texture3D, texture);
                    GL.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0, Width, Height, Depth, format, type, IntPtr.Zero);
                    refused = RefusedByDriver();
                }
                GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                GL.DeleteBuffer(buffer);
                if (refused)
                {
                    // The old texture still holds everything; keep drawing from it.
                    GL.DeleteTexture(texture);
                    GL.ActiveTexture(TextureUnit.Texture0);
                    return false;
                }
                GL.DeleteTexture(Texture);
            }
            GL.ActiveTexture(TextureUnit.Texture0);
            Texture = texture;
            Layers = layers;
            MemoryBudget.AddGpu(added);
            return true;
        }

        public bool Upload<T>(int slot, T[] texels) where T : struct
        {
            (int x, int y, int z) = grid.Origin(slot);
            // Drain unrelated errors first so this result belongs to this slot upload.
            DrainGlErrors();
            GL.ActiveTexture(TextureUnit.Texture7);
            GL.BindTexture(TextureTarget.Texture3D, Texture);
            GL.TexSubImage3D(TextureTarget.Texture3D, 0, x, y, z, grid.SizeX, grid.SizeY, grid.SizeZ,
                format, type, texels);
            GL.ActiveTexture(TextureUnit.Texture0);
            ErrorCode firstError = ErrorCode.NoError;
            for (int i = 0; i < 16; i++)
            {
                ErrorCode error = GL.GetError();
                if (error == ErrorCode.NoError) break;
                if (firstError == ErrorCode.NoError) firstError = error;
            }
            if (firstError == ErrorCode.NoError) return true;
            _chunkGpuUploadFailed = true;
            if (firstError == ErrorCode.OutOfMemory) MemoryBudget.NoteGpuOutOfMemory();
            System.Diagnostics.Trace.WriteLine(
                $"3D chunk texture slot upload failed: OpenGL {firstError}, slot {slot}, texture {Texture}.");
            return false;
        }

        public void Bind(TextureUnit unit)
        {
            GL.ActiveTexture(unit);
            GL.BindTexture(TextureTarget.Texture3D, Texture);
        }

        public void Delete()
        {
            if (Texture == 0) return;
            GL.DeleteTexture(Texture);
            MemoryBudget.AddGpu(-Bytes);
            Texture = 0;
            Layers = 0;
        }
    }
}
