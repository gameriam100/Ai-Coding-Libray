namespace VoxelForge.Native;

[RegressionSuite]
internal static class FaceShadingDiagnostics
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static float Old(float faceLight, float orientation)
    {
        float raw = faceLight * 1f * 1f * orientation;
        float step = MathF.Floor(Math.Clamp((raw - 0.04f) / 0.96f, 0f, 1f) * 7f + 0.5f) / 7f;
        return 0.04f + step * 0.96f;
    }

    /// <summary>Open faces retain the original stepped sun response when skylight is full.</summary>
    private static void OpenFacesMatchTheOldSteps()
    {
        for (float faceLight = 0.3f; faceLight <= 1.05f; faceLight += 0.01f)
        foreach (float normalY in new[] { 1f, 0f, -1f })
        {
            float orientation = FaceShading.Orientation(normalY);
            Check(FaceShading.Outer(faceLight, 0f, 0f, orientation, 1f, 0f) == Old(faceLight, orientation),
                $"Face light {faceLight}, normal {normalY} differs from 1.6.");
        }
        Check(FaceShading.Outer(0f, 1f, 1f, 1f, 1f, 0f) == 1f, "A sunlit top is full.");
    }

    private static void ShadowsStaySmooth()
    {
        float previous = 0f;
        for (int i = 0; i <= 100; i++)
        {
            float sky = i / 100f;
            float value = FaceShading.Outer(0.72f, 0.22f, 0.81f, 0.81f, sky, 0f);
            Check(value >= previous && (i == 0 || value - previous < 0.02f), "Skylight must not band.");
            previous = value;
        }
        Check(FaceShading.Outer(0.36f, 0f, 1f, 0.81f, 0f, 1f) == 0.96f,
            "A lamp lights a face in the dark.");
    }

    private static void MissingSkylightDoesNotBlackenDaylitChunks()
    {
        float brightness = FaceShading.Outer(0.78f, 0.22f, 1f, 0.81f, 0f, 0f);
        Check(brightness >= 0.25f, $"A daylit face became too dark when its sky sample was zero: {brightness}.");
    }

    private static void InnerFacesIgnoreLight()
    {
        Check(FaceShading.Inner(0f) == 0.72f && FaceShading.Inner(1f) == 1f, "1.6 inner lighting.");
    }

    public static void RunAll()
    {
        OpenFacesMatchTheOldSteps();
        ShadowsStaySmooth();
        MissingSkylightDoesNotBlackenDaylitChunks();
        InnerFacesIgnoreLight();
    }
}
