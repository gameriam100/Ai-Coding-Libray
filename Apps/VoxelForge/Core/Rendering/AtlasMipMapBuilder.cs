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
                    float[] colorSums = new float[3];
                    float[] transparentColorSums = new float[3];
                    int[] samples = { i00, i10, i01, i11 };
                    foreach (int sample in samples)
                    {
                        float alpha = source[sample + 3] / 255f;
                        alphaSum += alpha;
                        for (int channel = 0; channel < 3; channel++)
                        {
                            float linear = SrgbToLinear[source[sample + channel]];
                            colorSums[channel] += linear * alpha;
                            transparentColorSums[channel] += linear;
                        }
                    }

                    for (int channel = 0; channel < 3; channel++)
                    {
                        float average = alphaSum > 0.0001f
                            ? colorSums[channel] / alphaSum
                            : transparentColorSums[channel] * 0.25f;
                        target[output + channel] = LinearToSrgb(average);
                    }
                    target[output + 3] = (byte)Math.Clamp((int)MathF.Round(alphaSum * (255f / 4f)), 0, 255);
                }
            }
        }

        return target;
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
