namespace VoxelForge.Native;

/// <summary>
/// Builds compact, color-correct mip levels for the block texture array.
/// Filtering is performed in linear light and keeps each texture-array layer isolated.
/// </summary>
internal static class AtlasMipMapBuilder
{
    private static readonly float[] SrgbToLinear = BuildSrgbLookup();

    public static byte[][] Build(byte[] basePixels, int width, int height, int layerCount)
    {
        ArgumentNullException.ThrowIfNull(basePixels);
        if (width <= 0 || height <= 0 || layerCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Mip dimensions and layer count must be positive.");
        if ((width & (width - 1)) != 0 || (height & (height - 1)) != 0)
            throw new ArgumentException("Mip dimensions must be powers of two.");
        int expectedLength = checked(width * height * layerCount * 4);
        if (basePixels.Length != expectedLength)
            throw new ArgumentException("The pixel buffer does not match the supplied dimensions.", nameof(basePixels));

        var levels = new List<byte[]> { basePixels };
        byte[] current = basePixels;
        int currentWidth = width;
        int currentHeight = height;

        while (currentWidth > 1 || currentHeight > 1)
        {
            int nextWidth = Math.Max(1, currentWidth / 2);
            int nextHeight = Math.Max(1, currentHeight / 2);
            current = Downsample(current, currentWidth, currentHeight, nextWidth, nextHeight, layerCount);
            levels.Add(current);
            currentWidth = nextWidth;
            currentHeight = nextHeight;
        }

        return levels.ToArray();
    }

    private static byte[] Downsample(
        byte[] source, int sourceWidth, int sourceHeight,
        int targetWidth, int targetHeight, int layerCount)
    {
        var target = new byte[checked(targetWidth * targetHeight * layerCount * 4)];
        int sourceLayerStride = sourceWidth * sourceHeight * 4;
        int targetLayerStride = targetWidth * targetHeight * 4;

        for (int layer = 0; layer < layerCount; layer++)
        {
            int sourceLayerOffset = layer * sourceLayerStride;
            int targetLayerOffset = layer * targetLayerStride;

            for (int y = 0; y < targetHeight; y++)
            {
                int sourceY = y * 2;
                int sourceY1 = Math.Min(sourceY + 1, sourceHeight - 1);
                for (int x = 0; x < targetWidth; x++)
                {
                    int sourceX = x * 2;
                    int sourceX1 = Math.Min(sourceX + 1, sourceWidth - 1);
                    int i00 = sourceLayerOffset + (sourceY * sourceWidth + sourceX) * 4;
                    int i10 = sourceLayerOffset + (sourceY * sourceWidth + sourceX1) * 4;
                    int i01 = sourceLayerOffset + (sourceY1 * sourceWidth + sourceX) * 4;
                    int i11 = sourceLayerOffset + (sourceY1 * sourceWidth + sourceX1) * 4;
                    int output = targetLayerOffset + (y * targetWidth + x) * 4;

                    float alphaSum = 0f;
                    float color0 = 0f, color1 = 0f, color2 = 0f;
                    float transparent0 = 0f, transparent1 = 0f, transparent2 = 0f;
                    Accumulate(source, i00, ref alphaSum, ref color0, ref color1, ref color2,
                        ref transparent0, ref transparent1, ref transparent2);
                    Accumulate(source, i10, ref alphaSum, ref color0, ref color1, ref color2,
                        ref transparent0, ref transparent1, ref transparent2);
                    Accumulate(source, i01, ref alphaSum, ref color0, ref color1, ref color2,
                        ref transparent0, ref transparent1, ref transparent2);
                    Accumulate(source, i11, ref alphaSum, ref color0, ref color1, ref color2,
                        ref transparent0, ref transparent1, ref transparent2);

                    target[output] = LinearToSrgb(alphaSum > 0.0001f ? color0 / alphaSum : transparent0 * 0.25f);
                    target[output + 1] = LinearToSrgb(alphaSum > 0.0001f ? color1 / alphaSum : transparent1 * 0.25f);
                    target[output + 2] = LinearToSrgb(alphaSum > 0.0001f ? color2 / alphaSum : transparent2 * 0.25f);
                    target[output + 3] = (byte)Math.Clamp((int)MathF.Round(alphaSum * (255f / 4f)), 0, 255);
                }
            }
        }

        return target;
    }

    private static void Accumulate(
        byte[] source, int index, ref float alphaSum,
        ref float color0, ref float color1, ref float color2,
        ref float transparent0, ref float transparent1, ref float transparent2)
    {
        float alpha = source[index + 3] / 255f;
        alphaSum += alpha;
        float value0 = SrgbToLinear[source[index]];
        float value1 = SrgbToLinear[source[index + 1]];
        float value2 = SrgbToLinear[source[index + 2]];
        color0 += value0 * alpha;
        color1 += value1 * alpha;
        color2 += value2 * alpha;
        transparent0 += value0;
        transparent1 += value1;
        transparent2 += value2;
    }

    private static float[] BuildSrgbLookup()
    {
        var lookup = new float[256];
        for (int i = 0; i < lookup.Length; i++)
        {
            float value = i / 255f;
            lookup[i] = value <= 0.04045f
                ? value / 12.92f
                : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
        }
        return lookup;
    }

    private static byte LinearToSrgb(float linear)
    {
        linear = Math.Clamp(linear, 0f, 1f);
        float srgb = linear <= 0.0031308f
            ? linear * 12.92f
            : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
    }
}
