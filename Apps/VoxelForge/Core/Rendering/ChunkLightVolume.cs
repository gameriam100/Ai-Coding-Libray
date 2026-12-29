using System.Buffers;

namespace VoxelForge.Native;

/// <summary>A light block in chunk-local block coordinates (may lie outside the chunk).</summary>
internal readonly record struct ChunkLightSource(int X, int Y, int Z, int Range);

/// <summary>
/// Per-chunk RG8 light texture over the 18^3 halo: R is skylight, G is block light.
/// Shaders sample it linearly at surface position + normal * 0.5, so solid cells
/// hold a darkened copy of the surrounding air and corners shade softly.
/// </summary>
internal static class ChunkLightVolume
{
    public const int Edge = 18;
    public const int CellCount = Edge * Edge * Edge;
    public const int ByteLength = CellCount * 2;
    public const float DefaultSolidFactor = 0.55f;
    private const int MaximumLightRange = 16;
    private const int MaximumLightDelta = MaximumLightRange + 2;
    private static readonly byte[][] SourceFalloff = CreateSourceFalloff();

    private static byte[][] CreateSourceFalloff()
    {
        int maximumDistanceSquared = 3 * MaximumLightDelta * MaximumLightDelta;
        var tables = new byte[MaximumLightRange + 1][];
        for (int range = 1; range <= MaximumLightRange; range++)
        {
            float radius = range + 1f;
            var table = new byte[maximumDistanceSquared + 1];
            for (int squaredDistance = 0; squaredDistance <= maximumDistanceSquared; squaredDistance++)
            {
                float distance = MathF.Max(0f, MathF.Sqrt(squaredDistance) - 1f);
                if (distance >= radius) continue;
                table[squaredDistance] = (byte)MathF.Round((1f - distance / radius) * 255f);
            }
            tables[range] = table;
        }
        return tables;
    }

    /// <param name="occupancy">(18 + 2 * padding)^3 cells; nonzero cells are solid.</param>
    /// <param name="sunLevels">Skylight levels 0..7 in the same layout, or empty for full skylight.</param>
    /// <param name="solidFactor">Solid cell brightness relative to its brightest air
    /// neighbour. Use 1 to switch corner shading off.</param>
    /// <param name="padding">Extra input cells around the 18^3 halo. Light that reaches the halo
    /// from further away is then the same in both chunks that share a texel.</param>
    /// <returns>18^3 texels as (x + 18 * (y + 18 * z)) * 2. Null when every texel is the
    /// default (full sun, no block light), or when there is no air to sample.</returns>
    public static byte[]? Build(ReadOnlySpan<byte> occupancy, ReadOnlySpan<byte> sunLevels,
        ReadOnlySpan<ChunkLightSource> sources, float solidFactor = DefaultSolidFactor, int padding = 0)
    {
        if (padding < 0) throw new ArgumentOutOfRangeException(nameof(padding));
        int edge = Edge + 2 * padding;
        int count = edge * edge * edge;
        if (occupancy.Length != count)
            throw new ArgumentException("Occupancy must be an 18^3 halo plus padding.", nameof(occupancy));
        if (!sunLevels.IsEmpty && sunLevels.Length != count)
            throw new ArgumentException("Skylight must match the occupancy layout.", nameof(sunLevels));

        var texels = new byte[count * 2];
        bool anyAir = false;
        int solidCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (occupancy[i] != 0) { solidCount++; continue; }
            anyAir = true;
            texels[i * 2] = sunLevels.IsEmpty ? byte.MaxValue : (byte)((Math.Min((int)sunLevels[i], 7) * 255 + 3) / 7);
        }
        if (!anyAir) return null;

        foreach (ChunkLightSource source in sources)
        {
            int range = Math.Clamp(source.Range, 1, MaximumLightRange);
            int reach = range + 2;
            byte[] falloff = SourceFalloff[range];
            int sx = source.X + 1 + padding, sy = source.Y + 1 + padding, sz = source.Z + 1 + padding;
            for (int z = Math.Max(0, sz - reach); z <= Math.Min(edge - 1, sz + reach); z++)
            for (int y = Math.Max(0, sy - reach); y <= Math.Min(edge - 1, sy + reach); y++)
            for (int x = Math.Max(0, sx - reach); x <= Math.Min(edge - 1, sx + reach); x++)
            {
                int i = x + edge * (y + edge * z);
                if (occupancy[i] != 0) continue;
                int dx = x - sx, dy = y - sy, dz = z - sz;
                byte value = falloff[dx * dx + dy * dy + dz * dz];
                if (value > texels[i * 2 + 1]) texels[i * 2 + 1] = value;
            }
        }

        // A separable 3x3x3 max filter gives the same neighbourhood maxima as
        // 27 reads per solid cell, but only scans the light volume three times.
        // Keep the original texels intact: the opposing-air wall test below reads them.
        if (solidCount > count / 3)
        {
            byte[]? first = null;
            byte[]? second = null;
            try
            {
                first = ArrayPool<byte>.Shared.Rent(count * 2);
                second = ArrayPool<byte>.Shared.Rent(count * 2);
                Span<byte> firstSpan = first.AsSpan(0, count * 2);
                Span<byte> secondSpan = second.AsSpan(0, count * 2);
                MaxFilterAxis(texels, firstSpan, edge, 0);
                MaxFilterAxis(firstSpan, secondSpan, edge, 1);
                MaxFilterAxis(secondSpan, firstSpan, edge, 2);

                for (int z = padding; z < padding + Edge; z++)
                for (int y = padding; y < padding + Edge; y++)
                for (int x = padding; x < padding + Edge; x++)
                {
                    int i = x + edge * (y + edge * z);
                    if (occupancy[i] == 0) continue;
                    int sun = firstSpan[i * 2], block = firstSpan[i * 2 + 1];

                    // A one-block wall has air on both sides of an axis: keep the darker
                    // side, or daylight shows as a bright line inside a closed room.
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
            }
            finally
            {
                if (first is not null) ArrayPool<byte>.Shared.Return(first);
                if (second is not null) ArrayPool<byte>.Shared.Return(second);
            }
        }
        else if (solidCount > 0)
        {
            // Sparse chunks are cheaper with the direct scan; avoid filtering mostly empty volumes.
            for (int z = padding; z < padding + Edge; z++)
            for (int y = padding; y < padding + Edge; y++)
            for (int x = padding; x < padding + Edge; x++)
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
        }



        if (padding > 0)
        {
            var halo = new byte[ByteLength];
            for (int z = 0; z < Edge; z++)
            for (int y = 0; y < Edge; y++)
                Array.Copy(texels, (padding + edge * (y + padding + edge * (z + padding))) * 2,
                    halo, Edge * (y + Edge * z) * 2, Edge * 2);
            texels = halo;
        }

        for (int i = 0; i < CellCount; i++)
            if (texels[i * 2] != byte.MaxValue || texels[i * 2 + 1] != 0) return texels;
        return null;
    }

    private static void MaxFilterAxis(ReadOnlySpan<byte> source, Span<byte> destination, int edge, int axis)
    {
        int stride = axis switch { 0 => 1, 1 => edge, _ => edge * edge };
        for (int z = 0; z < edge; z++)
        for (int y = 0; y < edge; y++)
        for (int x = 0; x < edge; x++)
        {
            int coordinate = axis == 0 ? x : axis == 1 ? y : z;
            int offset = (x + edge * (y + edge * z)) * 2;
            int sun = source[offset], block = source[offset + 1];
            if (coordinate > 0)
            {
                int neighbour = offset - stride * 2;
                sun = Math.Max(sun, source[neighbour]);
                block = Math.Max(block, source[neighbour + 1]);
            }
            if (coordinate + 1 < edge)
            {
                int neighbour = offset + stride * 2;
                sun = Math.Max(sun, source[neighbour]);
                block = Math.Max(block, source[neighbour + 1]);
            }
            destination[offset] = (byte)sun;
            destination[offset + 1] = (byte)block;
        }
    }

}
