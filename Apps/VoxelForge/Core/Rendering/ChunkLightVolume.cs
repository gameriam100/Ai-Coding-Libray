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

    /// <param name="occupancy">18^3 halo; nonzero cells are solid.</param>
    /// <param name="sunLevels">18^3 skylight levels 0..7, or empty for full skylight.</param>
    /// <param name="solidFactor">Solid cell brightness relative to its brightest air
    /// neighbour. Use 1 to switch corner shading off.</param>
    /// <returns>Texels as (x + 18 * (y + 18 * z)) * 2. Null when every texel is the
    /// default (full sun, no block light), or when there is no air to sample.</returns>
    public static byte[]? Build(ReadOnlySpan<byte> occupancy, ReadOnlySpan<byte> sunLevels,
        ReadOnlySpan<ChunkLightSource> sources, float solidFactor = DefaultSolidFactor)
    {
        if (occupancy.Length != CellCount)
            throw new ArgumentException("Occupancy must be an 18^3 halo.", nameof(occupancy));
        if (!sunLevels.IsEmpty && sunLevels.Length != CellCount)
            throw new ArgumentException("Skylight must be an 18^3 halo.", nameof(sunLevels));

        var texels = new byte[ByteLength];
        bool anyAir = false;
        for (int i = 0; i < CellCount; i++)
        {
            if (occupancy[i] != 0) continue;
            anyAir = true;
            texels[i * 2] = sunLevels.IsEmpty ? byte.MaxValue : (byte)((Math.Min((int)sunLevels[i], 7) * 255 + 3) / 7);
        }
        if (!anyAir) return null;

        foreach (ChunkLightSource source in sources)
        {
            float radius = Math.Clamp(source.Range, 1, 16) + 1f;
            int reach = (int)radius + 1;
            int sx = source.X + 1, sy = source.Y + 1, sz = source.Z + 1;
            for (int z = Math.Max(0, sz - reach); z <= Math.Min(Edge - 1, sz + reach); z++)
            for (int y = Math.Max(0, sy - reach); y <= Math.Min(Edge - 1, sy + reach); y++)
            for (int x = Math.Max(0, sx - reach); x <= Math.Min(Edge - 1, sx + reach); x++)
            {
                int i = x + Edge * (y + Edge * z);
                if (occupancy[i] != 0) continue;
                float dx = x - sx, dy = y - sy, dz = z - sz;
                // The sampled air cell is one step in front of the lit surface, so
                // a light block's own faces stay at full brightness.
                float distance = MathF.Max(0f, MathF.Sqrt(dx * dx + dy * dy + dz * dz) - 1f);
                if (distance >= radius) continue;
                byte value = (byte)MathF.Round((1f - distance / radius) * 255f);
                if (value > texels[i * 2 + 1]) texels[i * 2 + 1] = value;
            }
        }

        // Solid cells read only air texels, so one pass in place is enough.
        for (int z = 0, i = 0; z < Edge; z++)
        for (int y = 0; y < Edge; y++)
        for (int x = 0; x < Edge; x++, i++)
        {
            if (occupancy[i] == 0) continue;
            int sun = 0, block = 0;
            for (int nz = Math.Max(0, z - 1); nz <= Math.Min(Edge - 1, z + 1); nz++)
            for (int ny = Math.Max(0, y - 1); ny <= Math.Min(Edge - 1, y + 1); ny++)
            for (int nx = Math.Max(0, x - 1); nx <= Math.Min(Edge - 1, x + 1); nx++)
            {
                int n = nx + Edge * (ny + Edge * nz);
                if (occupancy[n] != 0) continue;
                sun = Math.Max(sun, texels[n * 2]);
                block = Math.Max(block, texels[n * 2 + 1]);
            }
            texels[i * 2] = (byte)MathF.Round(sun * solidFactor);
            texels[i * 2 + 1] = (byte)MathF.Round(block * solidFactor);
        }

        for (int i = 0; i < CellCount; i++)
            if (texels[i * 2] != byte.MaxValue || texels[i * 2 + 1] != 0) return texels;
        return null;
    }
}
