namespace VoxelForge.Native;

internal static class AtlasMipMapBuilderDiagnostics
{
    public static void RunAll()
    {
        VerifySolidColorsRemainStable();
        VerifyCheckerboardIsFilteredInLinearLight();
        VerifyTextureArrayLayersRemainIndependent();
    }

    private static void VerifySolidColorsRemainStable()
    {
        var pixels = new byte[4 * 4 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 37;
            pixels[i + 1] = 119;
            pixels[i + 2] = 203;
            pixels[i + 3] = 255;
        }

        byte[][] levels = AtlasMipMapBuilder.Build(pixels, 4, 4, 1);
        Require(levels.Length == 3, "A 4x4 texture must produce three mip levels.");
        foreach (byte[] level in levels)
        {
            for (int i = 0; i < level.Length; i += 4)
            {
                Require(level[i] == 37 && level[i + 1] == 119 && level[i + 2] == 203 && level[i + 3] == 255,
                    "Uniform texture colors changed while building mipmaps.");
            }
        }
    }

    private static void VerifyCheckerboardIsFilteredInLinearLight()
    {
        var pixels = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            int index = (y * 4 + x) * 4;
            byte value = ((x + y) & 1) == 0 ? (byte)0 : (byte)255;
            pixels[index] = value;
            pixels[index + 1] = value;
            pixels[index + 2] = value;
            pixels[index + 3] = 255;
        }

        byte[][] levels = AtlasMipMapBuilder.Build(pixels, 4, 4, 1);
        byte filtered = levels[1][0];
        Require(filtered >= 187 && filtered <= 189,
            "Black-and-white checkerboard mipmaps must average in linear light rather than darkening to gray.");
        Require(levels[2][0] >= 187 && levels[2][0] <= 189,
            "Repeated mip reduction introduced an unexpected color shift.");
    }

    private static void VerifyTextureArrayLayersRemainIndependent()
    {
        var pixels = new byte[2 * 2 * 2 * 4];
        for (int i = 0; i < 4; i++)
        {
            pixels[i * 4] = 0;
            pixels[i * 4 + 1] = 0;
            pixels[i * 4 + 2] = 255;
            pixels[i * 4 + 3] = 255;
            int second = (4 + i) * 4;
            pixels[second] = 255;
            pixels[second + 1] = 0;
            pixels[second + 2] = 0;
            pixels[second + 3] = 255;
        }

        byte[][] levels = AtlasMipMapBuilder.Build(pixels, 2, 2, 2);
        byte[] finalLevel = levels[^1];
        Require(finalLevel[0] == 0 && finalLevel[2] == 255,
            "The first texture-array layer was contaminated by another layer.");
        Require(finalLevel[4] == 255 && finalLevel[6] == 0,
            "The second texture-array layer was contaminated by another layer.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
