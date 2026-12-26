using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private void ApplyAtlasTextureFiltering(bool nearest)
    {
        if (_atlasTexture == 0 || _atlasNearestFilter == nearest) return;
        GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
        // Do not sample generated mip levels: they average the original 16x16
        // pixel art into smaller images. Filtering applies only to the base tile.
        int minFilter = (int)(nearest ? TextureMinFilter.Nearest : TextureMinFilter.Linear);
        int magFilter = (int)(nearest ? TextureMagFilter.Nearest : TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, minFilter);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, magFilter);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
        _atlasNearestFilter = nearest;
    }

    private bool EnsureScaledFramebuffer(int width, int height, int samples)
    {
        if (_scaledFramebufferUnavailable) return false;
        if (_multisampleUnavailable) samples = 0;
        // Compare the request, not the result: a refused multisample target must not
        // be retried (and the whole target rebuilt) on every frame.
        if (_scaledFramebuffer != 0 && _scaledWidth == width && _scaledHeight == height &&
            samples == _scaledSamples)
            return true;

        DeleteScaledFramebufferResources();
        int requestedSamples = samples;
        long resolveBytes = (long)width * height * 8L;
        long multisampleBytes = (long)width * height * 8L * samples;
        if (samples > 0 && MemoryBudget.GpuBytes + resolveBytes + multisampleBytes > MemoryBudget.GpuLimitBytes)
        {
            samples = 0;
            multisampleBytes = 0;
        }

        _scaledFramebuffer = GL.GenFramebuffer();
        _scaledColorTexture = GL.GenTexture();
        _scaledDepthBuffer = GL.GenRenderbuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _scaledFramebuffer);

        GL.BindTexture(TextureTarget.Texture2D, _scaledColorTexture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8,
            width, height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        _scaledFilterCrisp = true;
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _scaledColorTexture, 0);

        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _scaledDepthBuffer);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.DepthComponent24, width, height);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            RenderbufferTarget.Renderbuffer, _scaledDepthBuffer);

        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        if (status != FramebufferErrorCode.FramebufferComplete)
        {
            DeleteScaledFramebufferResources();
            _scaledFramebufferUnavailable = true;
            return false;
        }

        if (samples > 0 && !TryCreateMultisampleTarget(width, height, samples))
        {
            _multisampleUnavailable = true;
            samples = 0;
            multisampleBytes = 0;
        }

        _scaledWidth = width;
        _scaledHeight = height;
        _scaledSamples = requestedSamples;
        _scaledGpuBytes = resolveBytes + multisampleBytes;
        MemoryBudget.AddGpu(_scaledGpuBytes);
        return true;
    }

    private bool TryCreateMultisampleTarget(int width, int height, int samples)
    {
        _multisampleFramebuffer = GL.GenFramebuffer();
        _multisampleColorBuffer = GL.GenRenderbuffer();
        _multisampleDepthBuffer = GL.GenRenderbuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _multisampleFramebuffer);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _multisampleColorBuffer);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, samples,
            RenderbufferStorage.Rgba8, width, height);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            RenderbufferTarget.Renderbuffer, _multisampleColorBuffer);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _multisampleDepthBuffer);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, samples,
            RenderbufferStorage.DepthComponent24, width, height);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            RenderbufferTarget.Renderbuffer, _multisampleDepthBuffer);
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        if (status == FramebufferErrorCode.FramebufferComplete) return true;
        DeleteMultisampleTarget();
        return false;
    }

    private void DeleteMultisampleTarget()
    {
        if (_multisampleFramebuffer != 0) GL.DeleteFramebuffer(_multisampleFramebuffer);
        if (_multisampleColorBuffer != 0) GL.DeleteRenderbuffer(_multisampleColorBuffer);
        if (_multisampleDepthBuffer != 0) GL.DeleteRenderbuffer(_multisampleDepthBuffer);
        _multisampleFramebuffer = _multisampleColorBuffer = _multisampleDepthBuffer = 0;
    }

    private void DeleteScaledFramebufferResources()
    {
        DeleteMultisampleTarget();
        if (_scaledFramebuffer != 0) GL.DeleteFramebuffer(_scaledFramebuffer);
        if (_scaledColorTexture != 0) GL.DeleteTexture(_scaledColorTexture);
        if (_scaledDepthBuffer != 0) GL.DeleteRenderbuffer(_scaledDepthBuffer);
        _scaledFramebuffer = 0;
        _scaledColorTexture = 0;
        _scaledDepthBuffer = 0;
        _scaledWidth = 0;
        _scaledHeight = 0;
        _scaledSamples = 0;
        MemoryBudget.AddGpu(-_scaledGpuBytes);
        _scaledGpuBytes = 0;
    }

    private void PresentScaledFrame(int destinationFramebuffer, int renderWidth, int renderHeight,
        int outputWidth, int outputHeight, bool linear)
    {
        if (_multisampleFramebuffer != 0)
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _multisampleFramebuffer);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _scaledFramebuffer);
            GL.BlitFramebuffer(0, 0, renderWidth, renderHeight, 0, 0, renderWidth, renderHeight,
                ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        }

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, destinationFramebuffer);
        GL.Viewport(0, 0, outputWidth, outputHeight);
        GL.Disable(EnableCap.DepthTest);
        GL.Disable(EnableCap.CullFace);
        GL.Disable(EnableCap.Blend);
        GL.DepthMask(false);
        GL.UseProgram(_presentProgram);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _scaledColorTexture);
        if (_scaledFilterCrisp == linear)
        {
            int filter = (int)(linear ? TextureMagFilter.Linear : TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, filter);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, filter);
            _scaledFilterCrisp = !linear;
        }
        if (_presentUvScaleLoc == 0 && _presentUvMaxLoc == 0)
        {
            _presentUvScaleLoc = GL.GetUniformLocation(_presentProgram, "uUvScale");
            _presentUvMaxLoc = GL.GetUniformLocation(_presentProgram, "uUvMax");
        }
        GL.Uniform1(_presentTextureLoc, 0);
        GL.Uniform2(_presentUvScaleLoc, renderWidth / (float)_scaledWidth, renderHeight / (float)_scaledHeight);
        // Stay half a texel inside so filtering never reads beyond the drawn corner.
        GL.Uniform2(_presentUvMaxLoc, (renderWidth - 0.5f) / _scaledWidth, (renderHeight - 0.5f) / _scaledHeight);
        GL.BindVertexArray(_presentVao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        _lastTotalDrawCalls++;
        GL.BindVertexArray(0);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        GL.DepthMask(true);
        GL.Enable(EnableCap.DepthTest);
    }

    public long VideoMemoryBytes { get; private set; }

    /// <summary>Dedicated video memory from the vendor extensions, else the registry.</summary>
    private long QueryVideoMemoryBytes()
    {
        while (GL.GetError() != ErrorCode.NoError) { }
        // GL_NVX_gpu_memory_info dedicated video memory, in KiB.
        GL.GetInteger((GetPName)0x9047, out int nvidiaKb);
        if (GL.GetError() == ErrorCode.NoError && nvidiaKb > 0) return nvidiaKb * 1024L;
        // GL_ATI_meminfo reports free memory, close enough right after startup.
        var free = new int[4];
        GL.GetInteger((GetPName)0x87FB, free);
        if (GL.GetError() == ErrorCode.NoError && free[0] > 0) return free[0] * 1024L;
        return CpuHardwareProfile.TryReadVideoMemoryBytes(GpuRenderer);
    }

    private static float[] BuildCrosshairVertices()
    {
        var vertices = new List<float>(144);

        static void AddVertex(List<float> target, float x, float y)
        {
            target.Add(x);
            target.Add(y);
            target.Add(0f);
        }

        static void AddRectangle(List<float> target, float left, float bottom, float right, float top)
        {
            AddVertex(target, left, bottom);
            AddVertex(target, right, bottom);
            AddVertex(target, right, top);
            AddVertex(target, left, bottom);
            AddVertex(target, right, top);
            AddVertex(target, left, top);
        }

        AddRectangle(vertices, -11f, -2.5f, -3f, 2.5f);
        AddRectangle(vertices, 3f, -2.5f, 11f, 2.5f);
        AddRectangle(vertices, -2.5f, 3f, 2.5f, 11f);
        AddRectangle(vertices, -2.5f, -11f, 2.5f, -3f);
        AddRectangle(vertices, -10f, -1f, -3.5f, 1f);
        AddRectangle(vertices, 3.5f, -1f, 10f, 1f);
        AddRectangle(vertices, -1f, 3.5f, 1f, 10f);
        AddRectangle(vertices, -1f, -10f, 1f, -3.5f);
        return vertices.ToArray();
    }

    private void DrawCrosshair(int pixelWidth, int pixelHeight)
    {
        if (_crosshairVertexCount < 48 || _crosshairVao == 0) return;

        GL.Disable(EnableCap.DepthTest);
        GL.Disable(EnableCap.CullFace);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.UseProgram(_lineProgram);

        Matrix4 model = Matrix4.CreateScale(
            2f / Math.Max(1, pixelWidth),
            2f / Math.Max(1, pixelHeight),
            1f);
        Matrix4 identity = Matrix4.Identity;
        GL.UniformMatrix4(_lineModelLoc, true, ref model);
        GL.UniformMatrix4(_lineViewLoc, true, ref identity);
        GL.UniformMatrix4(_lineProjectionLoc, true, ref identity);
        GL.BindVertexArray(_crosshairVao);
        GL.Uniform4(_lineColorLoc, 0.035f, 0.045f, 0.06f, 0.95f);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 24);
        GL.Uniform4(_lineColorLoc, 1f, 1f, 1f, 0.95f);
        GL.DrawArrays(PrimitiveType.Triangles, 24, 24);
        GL.BindVertexArray(0);

        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.Enable(EnableCap.DepthTest);
        _lastTotalDrawCalls += 2;
    }

}
