using System;

namespace VoxelForge.Native;

/// <summary>
/// How bright a face is, as 1.6 drew it. The block and ray shaders mirror this
/// (ShadeFunctions in RendererTypes.cs): change both together.
/// </summary>
internal static class FaceShading
{
    private const float Floor = 0.04f;

    /// <summary>Top faces are full, the bottom gets 0.62.</summary>
    public static float Orientation(float normalY) => 0.62f + 0.38f * Math.Clamp(normalY * 0.5f + 0.5f, 0f, 1f);

    /// <summary>1.6 rounded brightness to 8 levels, 7 steps above the floor.</summary>
    public static float Step(float raw) =>
        Floor + MathF.Floor(Math.Clamp((raw - Floor) / 0.96f, 0f, 1f) * 7f + 0.5f) / 7f * 0.96f;

    /// <summary>
    /// Sun and face direction are stepped, so open flat faces match 1.6; skylight with soft
    /// corners (<paramref name="exposure"/>) and lamps stay smooth, so shadows do not band.
    /// </summary>
    public static float Outer(float faceLight, float orientation, float exposure, float blockLight) =>
        Math.Clamp(Math.Max(Step(faceLight * orientation) * exposure, blockLight * 0.96f), Floor, 1f);

    /// <summary>Faces inside a 3D block: a fixed floor plus the sun, no skylight or lamps.</summary>
    public static float Inner(float sun) => 0.72f + 0.28f * sun;
}
