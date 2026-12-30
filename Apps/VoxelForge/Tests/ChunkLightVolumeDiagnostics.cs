using System;
using System.Linq;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class ChunkLightVolumeDiagnostics
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Chunk light volume: " + message);
    }

    private static byte[]? BuildReference(ReadOnlySpan<byte> occupancy, ReadOnlySpan<byte> sunLevels,
        ReadOnlySpan<ChunkLightSource> sources, float solidFactor, int padding)
    {
        int edge = ChunkLightVolume.Edge + 2 * padding;
        int count = edge * edge * edge;
        var texels = new byte[count * 2];
        bool anyAir = false;
        for (int i = 0; i < count; i++)
        {
            if (occupancy[i] != 0) continue;
            anyAir = true;
            texels[i * 2] = sunLevels.IsEmpty ? byte.MaxValue :
                (byte)((Math.Min((int)sunLevels[i], 7) * 255 + 3) / 7);
        }
        if (!anyAir) return null;

        foreach (ChunkLightSource source in sources)
        {
            float radius = Math.Clamp(source.Range, 1, 16) + 1f;
            int reach = (int)radius + 1;
            int sx = source.X + 1 + padding, sy = source.Y + 1 + padding, sz = source.Z + 1 + padding;
            for (int z = Math.Max(0, sz - reach); z <= Math.Min(edge - 1, sz + reach); z++)
            for (int y = Math.Max(0, sy - reach); y <= Math.Min(edge - 1, sy + reach); y++)
            for (int x = Math.Max(0, sx - reach); x <= Math.Min(edge - 1, sx + reach); x++)
            {
                int i = x + edge * (y + edge * z);
                if (occupancy[i] != 0) continue;
                float dx = x - sx, dy = y - sy, dz = z - sz;
                float distance = MathF.Max(0f, MathF.Sqrt(dx * dx + dy * dy + dz * dz) - 1f);
                if (distance >= radius) continue;
                byte value = (byte)MathF.Round((1f - distance / radius) * 255f);
                if (value > texels[i * 2 + 1]) texels[i * 2 + 1] = value;
            }
        }

        for (int z = padding; z < padding + ChunkLightVolume.Edge; z++)
        for (int y = padding; y < padding + ChunkLightVolume.Edge; y++)
        for (int x = padding; x < padding + ChunkLightVolume.Edge; x++)
        {
            int i = x + edge * (y + edge * z);
            if (occupancy[i] == 0) continue;
            int sun = 0, block = 0;
            for (int nz = Math.Max(0, z - 1); nz <= Math.Min(edge - 1, z + 1); nz++)
            for (int ny = Math.Max(0, y - 1); ny <= Math.Min(edge - 1, y + 1); ny++)
            for (int nx = Math.Max(0, x - 1); nx <= Math.Min(edge - 1, x + 1); nx++)
            {
                int n = nx + edge * (ny + edge * nz);
                if (occupancy[n] != 0) continue;
                sun = Math.Max(sun, texels[n * 2]);
                block = Math.Max(block, texels[n * 2 + 1]);
            }
            for (int stride = 1; stride <= edge * edge; stride *= edge)
            {
                int along = stride == 1 ? x : stride == edge ? y : z;
                if (along == 0 || along == edge - 1) continue;
                int low = i - stride, high = i + stride;
                if (occupancy[low] != 0 || occupancy[high] != 0) continue;
                sun = Math.Min(sun, Math.Min((int)texels[low * 2], texels[high * 2]));
                block = Math.Min(block, Math.Min((int)texels[low * 2 + 1], texels[high * 2 + 1]));
            }
            texels[i * 2] = (byte)MathF.Round(sun * solidFactor);
            texels[i * 2 + 1] = (byte)MathF.Round(block * solidFactor);
        }

        if (padding > 0)
        {
            var halo = new byte[ChunkLightVolume.ByteLength];
            for (int z = 0; z < ChunkLightVolume.Edge; z++)
            for (int y = 0; y < ChunkLightVolume.Edge; y++)
                Array.Copy(texels, (padding + edge * (y + padding + edge * (z + padding))) * 2,
                    halo, ChunkLightVolume.Edge * (y + ChunkLightVolume.Edge * z) * 2,
                    ChunkLightVolume.Edge * 2);
            texels = halo;
        }

        for (int i = 0; i < ChunkLightVolume.CellCount; i++)
            if (texels[i * 2] != byte.MaxValue || texels[i * 2 + 1] != 0) return texels;
        return null;
    }

    private static void FullSunMapCanBeSkippedWithoutChangingTexels()
    {
        var occupancy = new byte[ChunkLightVolume.CellCount];
        for (int z = 1; z < ChunkLightVolume.Edge - 1; z++)
        for (int y = 1; y < ChunkLightVolume.Edge - 1; y++)
        for (int x = 1; x < ChunkLightVolume.Edge - 1; x++)
            if ((x + y * 3 + z * 5) % 4 == 0)
                occupancy[x + ChunkLightVolume.Edge * (y + ChunkLightVolume.Edge * z)] = 1;

        var fullSun = new byte[ChunkLightVolume.CellCount];
        Array.Fill(fullSun, (byte)7);
        byte[]? mapped = ChunkLightVolume.Build(occupancy, fullSun,
            ReadOnlySpan<ChunkLightSource>.Empty, 0.7f);
        byte[]? implicitSun = ChunkLightVolume.Build(occupancy, ReadOnlySpan<byte>.Empty,
            ReadOnlySpan<ChunkLightSource>.Empty, 0.7f);
        Check(mapped is null ? implicitSun is null : implicitSun is not null && mapped.AsSpan().SequenceEqual(implicitSun),
            "Skipping a full-sun map changed the chunk light texture.");
    }

    public static void RunAll()
    {
        FullSunMapCanBeSkippedWithoutChangingTexels();
        var random = new Random(77129);
        for (int sample = 0; sample < 12; sample++)
        {
            int padding = sample % 3;
            int edge = ChunkLightVolume.Edge + padding * 2;
            int count = edge * edge * edge;
            var occupancy = new byte[count];
            var sun = new byte[count];
            for (int i = 0; i < count; i++)
            {
                occupancy[i] = (byte)(random.Next(100) < (sample % 4 == 0 ? 12 : 48) ? 1 : 0);
                sun[i] = (byte)random.Next(8);
            }
            var sources = Enumerable.Range(1, 16)
                .Select(range => new ChunkLightSource(range - 1, range % 16, range * 7 % 16, range))
                .ToArray();
            float solidFactor = sample % 2 == 0 ? 0.55f : 1f;
            byte[]? expected = BuildReference(occupancy, sun, sources, solidFactor, padding);
            byte[]? actual = ChunkLightVolume.Build(occupancy, sun, sources, solidFactor, padding);
            Check(expected is null ? actual is null : actual is not null && expected.AsSpan().SequenceEqual(actual),
                $"The optimized light filter changed sample {sample}.");
        }

        var allAir = new byte[ChunkLightVolume.CellCount];
        Check(ChunkLightVolume.Build(allAir, ReadOnlySpan<byte>.Empty, ReadOnlySpan<ChunkLightSource>.Empty) is null,
            "An open chunk should use the reserved full-sun slot.");
        var allSolid = Enumerable.Repeat((byte)1, ChunkLightVolume.CellCount).ToArray();
        Check(ChunkLightVolume.Build(allSolid, ReadOnlySpan<byte>.Empty, ReadOnlySpan<ChunkLightSource>.Empty) is null,
            "A completely solid volume should not create a light slot.");
    }
}
