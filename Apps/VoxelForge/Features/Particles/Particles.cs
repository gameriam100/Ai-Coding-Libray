using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private const double BlockEditFadeSeconds = 0.32;
    private const int MaximumParticleCount = 384;

    private bool IsCellInsideCurrentView(Cell cell)
    {
        Point3D center = new(cell.X + 0.5, cell.Y + 0.5, cell.Z + 0.5);
        if (CurrentCamera is not ProjectionCamera camera) return false;
        Vector3D forward = camera.LookDirection;
        if (forward.LengthSquared < 1e-10) return false;
        forward.Normalize();
        Vector3D relative = center - camera.Position;
        double depth = Vector3D.DotProduct(relative, forward);
        if (depth < camera.NearPlaneDistance || depth > camera.FarPlaneDistance) return false;
        Point? point = ProjectWorldPoint(center);
        if (point is null) return false;
        const double margin = 48.0;
        return point.Value.X >= -margin && point.Value.X <= OpenGlViewport.ActualWidth + margin &&
               point.Value.Y >= -margin && point.Value.Y <= OpenGlViewport.ActualHeight + margin;
    }

    private void SpawnParticleBurst(Cell cell, BlockDefinition block, bool breaking)
    {
        if (!_particlesEnabled) return;

        const int maxParticles = MaximumParticleCount;
        int burstCount = breaking ? 6 : 4;
        Span<(int X, int Y, int Z)> openFaces = stackalloc (int, int, int)[6];
        int openFaceCount = 0;
        foreach (var normal in ParticleFaceNormals)
        {
            var neighbor = new Cell(cell.X + normal.X, cell.Y + normal.Y, cell.Z + normal.Z);
            if (!InBounds(neighbor) || !_voxels.ContainsKey(neighbor)) openFaces[openFaceCount++] = normal;
        }
        for (int i = 0; i < burstCount && openFaceCount > 0; i++)
        {
            if (_particles.Count >= maxParticles) break;
            var normal = openFaces[Random.Shared.Next(openFaceCount)];
            double size = breaking ? 0.075 + Random.Shared.NextDouble() * 0.085 : 0.065 + Random.Shared.NextDouble() * 0.065;
            double halfDiagonal = size * Math.Sqrt(3.0) * 0.5;
            double faceClearance = 0.5 + halfDiagonal + 0.018;
            Vector3D tangentA = normal.X != 0 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
            Vector3D tangentB = Vector3D.CrossProduct(new Vector3D(normal.X, normal.Y, normal.Z), tangentA);
            tangentB.Normalize();
            Vector3D n = new(normal.X, normal.Y, normal.Z);
            Vector3D position = new Vector3D(cell.X + 0.5, cell.Y + 0.5, cell.Z + 0.5) + n * faceClearance
                + tangentA * ((Random.Shared.NextDouble() - 0.5) * 0.74)
                + tangentB * ((Random.Shared.NextDouble() - 0.5) * 0.74);
            Vector3D tangentVelocity = tangentA * ((Random.Shared.NextDouble() - 0.5) * 1.9)
                + tangentB * ((Random.Shared.NextDouble() - 0.5) * 1.9);
            Vector3D velocity = n * (breaking ? 2.0 + Random.Shared.NextDouble() * 2.3 : 1.4 + Random.Shared.NextDouble() * 1.8)
                + tangentVelocity;
            Color sampled = SampleParticleTextureColor(block, normal);
            double brightness = 0.82 + Random.Shared.NextDouble() * 0.34;
            Color color = Color.FromRgb(
                (byte)Math.Clamp((int)Math.Round(sampled.R * brightness), 0, 255),
                (byte)Math.Clamp((int)Math.Round(sampled.G * brightness), 0, 255),
                (byte)Math.Clamp((int)Math.Round(sampled.B * brightness), 0, 255));
            var particle = _particlePool.Count > 0 ? _particlePool.Pop() : new ParticleState();
            particle.Position = position;
            particle.Velocity = velocity;
            particle.Rotation = new Vector3D(Random.Shared.NextDouble() * Math.PI, Random.Shared.NextDouble() * Math.PI, Random.Shared.NextDouble() * Math.PI);
            particle.Spin = new Vector3D((Random.Shared.NextDouble() - 0.5) * 18, (Random.Shared.NextDouble() - 0.5) * 18, (Random.Shared.NextDouble() - 0.5) * 18);
            particle.Color = color;
            particle.Size = size;
            particle.Age = 0;
            particle.MaxLife = breaking ? 0.34 + Random.Shared.NextDouble() * 0.22 : 0.28 + Random.Shared.NextDouble() * 0.18;
            particle.Gravity = breaking ? 7.2 : 5.4;
            particle.Drag = breaking ? 1.05 : 1.35;
            particle.IsEditAnimation = false;
            particle.IsFadeIn = false;
            _particles.Add(particle);
        }

        // A short, block-sized edit animation is separate from the chunk mesh.
        // It never changes the alpha or fade state of neighbouring blocks.
        if (_particles.Count < maxParticles)
        {
            var edit = _particlePool.Count > 0 ? _particlePool.Pop() : new ParticleState();
            edit.Position = new Vector3D(cell.X + 0.5, cell.Y + 0.5, cell.Z + 0.5);
            edit.Velocity = new Vector3D(0, 0, 0);
            edit.Rotation = new Vector3D(0, 0, 0);
            edit.Spin = new Vector3D(0, 0, 0);
            edit.Color = block.Color;
            edit.Size = 1.0;
            edit.Age = 0;
            edit.MaxLife = BlockEditFadeSeconds;
            edit.Gravity = 0;
            edit.Drag = 0;
            edit.IsEditAnimation = true;
            edit.IsFadeIn = !breaking;
            _particles.Add(edit);
        }

        if (_particles.Count > 0 && !_particleTimer.IsEnabled)
        {
            _lastParticleTick = DateTime.UtcNow;
            _particleTimer.Start();
        }
    }

    private Color SampleParticleTextureColor(BlockDefinition block, (int X, int Y, int Z) face)
    {
        BitmapSource? source = Random.Shared.Next(3) switch
        {
            0 => block.TopTexture ?? block.Texture,
            1 => block.SideTexture ?? block.Texture,
            _ => block.BottomTexture ?? block.Texture
        };
        if (source is null) return block.Color;
        if (!_particleTextureColorCache.TryGetValue(source, out var colors))
        {
            try
            {
                BitmapSource bitmap = source.Format == PixelFormats.Bgra32
                    ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                int stride = bitmap.PixelWidth * 4;
                byte[] pixels = new byte[stride * bitmap.PixelHeight];
                bitmap.CopyPixels(pixels, stride, 0);
                colors = new Color[bitmap.PixelWidth * bitmap.PixelHeight];
                int colorCount = 0;
                // Transparent texels often contain white RGB padding. Sampling them
                // as opaque particles creates isolated white sparks around edited blocks.
                for (int y = 0; y < bitmap.PixelHeight; y++)
                    for (int x = 0; x < bitmap.PixelWidth; x++)
                    {
                        int p = y * stride + x * 4;
                        if (pixels[p + 3] < 224) continue;
                        colors[colorCount++] = Color.FromRgb(pixels[p + 2], pixels[p + 1], pixels[p]);
                    }
                Array.Resize(ref colors, colorCount);
                _particleTextureColorCache[source] = colors;
            }
            catch { return block.Color; }
        }
        return colors.Length == 0 ? block.Color : colors[Random.Shared.Next(colors.Length)];
    }

    private void UploadParticlesToRenderer()
    {
        if (!_openGlAvailable) return;
        if (_particles.Count == 0)
        {
            _renderBackend.SetParticles(Array.Empty<ParticleInstance>());
            RequestViewportRender();
            return;
        }
        int uploadCount = Math.Min(_particles.Count, _particleUploadBuffer.Length);
        for (int i = 0; i < uploadCount; i++)
        {
            var p = _particles[i];
            double lifeRatio = Math.Clamp(1.0 - p.Age / Math.Max(0.001, p.MaxLife), 0.0, 1.0);
            double progress = 1.0 - lifeRatio;
            double popEase = 1.0 - Math.Pow(1.0 - progress, 3.0);
            double popOvershoot = Math.Sin(progress * Math.PI) * 0.10;
            double scale = p.IsEditAnimation
                ? p.IsFadeIn
                    ? 0.12 + 0.88 * popEase + popOvershoot
                    : Math.Max(0.08, 1.0 - 0.90 * Math.Pow(progress, 0.88))
                : p.Size * (lifeRatio < 0.30 ? lifeRatio / 0.30 : 1.0);
            float alpha = p.IsEditAnimation
                ? (float)(p.IsFadeIn ? Math.Sqrt(progress) : lifeRatio)
                : 1f;
            // Original Three.js particle material is opaque; particles fade by shrinking,
            // not by alpha blending. Keep the same solid pixel-color cubes in the native renderer.
            _particleUploadBuffer[i] = new ParticleInstance(
                (float)p.Position.X, (float)p.Position.Y, (float)p.Position.Z, (float)Math.Max(0.001, scale),
                p.Color.R / 255f, p.Color.G / 255f, p.Color.B / 255f, alpha,
                (float)p.Rotation.X, (float)p.Rotation.Y, (float)p.Rotation.Z);
        }
        _renderBackend.SetParticles(_particleUploadBuffer, uploadCount);
        RequestViewportRender();
    }

    private void ParticleTimer_Tick(object? sender, EventArgs e)
    {
        long started = _benchmarkRunning ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try { ParticleTimer_TickCore(sender, e); }
        finally
        {
            if (started > 0)
                _performancePhases.RecordParticleTick((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }
    }

    private void ParticleTimer_TickCore(object? sender, EventArgs e)
    {
        if (_particles.Count == 0)
        {
            _particleTimer.Stop();
            _renderBackend.SetParticles(Array.Empty<ParticleInstance>());
            RequestViewportRender();
            return;
        }
        DateTime now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastParticleTick).TotalSeconds, 0.0, 0.05);
        _lastParticleTick = now;
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var particle = _particles[i];
            particle.Age += dt;
            if (particle.Age >= particle.MaxLife)
            {
                _particles.RemoveAt(i);
                _particlePool.Push(particle);
                continue;
            }
            particle.Velocity = new Vector3D(particle.Velocity.X,
                particle.Velocity.Y - particle.Gravity * dt, particle.Velocity.Z);
            particle.Velocity *= Math.Exp(-particle.Drag * dt);
            particle.Position += particle.Velocity * dt;
            particle.Rotation += particle.Spin * dt;
        }
        UploadParticlesToRenderer();
        if (_particles.Count == 0) _particleTimer.Stop();
    }

}
