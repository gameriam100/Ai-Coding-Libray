namespace VoxelForge.Native;

[RegressionSuite]
internal static class FaceShadingDiagnostics
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>The 1.6 formula for an open face: everything multiplied, then rounded.</summary>
    private static float Old(float faceLight, float orientation)
    {
        float raw = faceLight * 1f * 1f * orientation;
        float step = MathF.Floor(Math.Clamp((raw - 0.04f) / 0.96f, 0f, 1f) * 7f + 0.5f) / 7f;
        return 0.04f + step * 0.96f;
    }

    private static void OpenFacesMatchTheOldSteps()
    {
        for (float faceLight = 0.3f; faceLight <= 1.05f; faceLight += 0.01f)
        foreach (float normalY in new[] { 1f, 0f, -1f })
        {
            float orientation = FaceShading.Orientation(normalY);
            Check(FaceShading.Outer(faceLight, orientation, 1f, 0f) == Old(faceLight, orientation),
                $"Face light {faceLight}, normal {normalY} differs from 1.6.");
        }
        // Noon: top full, sides and bottom on their steps.
        Check(FaceShading.Outer(1f, 1f, 1f, 0f) == 1f, "A sunlit top is full.");
        Check(Math.Abs(FaceShading.Outer(0.72f, FaceShading.Orientation(0f), 1f, 0f) - 0.5886f) < 0.001f, "Side step.");
        Check(Math.Abs(FaceShading.Outer(0.72f, FaceShading.Orientation(-1f), 1f, 0f) - 0.4514f) < 0.001f, "Bottom step.");
    }

    private static void ShadowsStaySmooth()
    {
        float previous = 0f;
        for (int i = 0; i <= 100; i++)
        {
            float exposure = 0.04f + 0.96f * i / 100f;
            float value = FaceShading.Outer(0.72f, 0.81f, exposure, 0f);
            Check(value >= previous && (i == 0 || value - previous < 0.02f), "Skylight must not band.");
            previous = value;
        }
        Check(FaceShading.Outer(0.36f, 0.81f, 0.04f, 1f) == 0.96f, "A lamp lights a face in the dark.");
    }

    private static void InnerFacesIgnoreLight()
    {
        Check(FaceShading.Inner(0f) == 0.72f && FaceShading.Inner(1f) == 1f, "1.6 inner lighting.");
    }

    public static void RunAll()
    {
        OpenFacesMatchTheOldSteps();
        ShadowsStaySmooth();
        InnerFacesIgnoreLight();
    }
}
