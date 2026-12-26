namespace VoxelForge.Native;

/// <summary>
/// Rules for swapping a 32^3 region between its chunks and its far mesh, and for
/// choosing what to give up when GPU memory runs out.
/// </summary>
internal static class RegionLod
{
    public const float Hysteresis = 8f;
    public const float MinimumDistance = 48f;
    public const float MaximumDistance = 160f;

    /// <summary>
    /// Blocks from the camera beyond which a region is drawn as one mesh: where a
    /// block is about 16 pixels wide, scaled by the hardware tier and never nearer than
    /// the minimum (weak machines would otherwise swap while blocks are still large).
    /// </summary>
    public static float SwitchDistance(double renderWidth, double horizontalFov, double tierScale)
    {
        double tangent = Math.Tan(Math.Clamp(horizontalFov, 0.05, Math.PI - 0.05) * 0.5);
        double distance = Math.Clamp(renderWidth / (32.0 * tangent), MinimumDistance, MaximumDistance) * tierScale;
        return (float)Math.Max(MinimumDistance, distance);
    }

    /// <summary>A region keeps its current form inside the hysteresis band.</summary>
    public static bool WantsFar(bool isFar, float distance, float switchDistance) =>
        switchDistance > 0f && distance > switchDistance + (isFar ? -Hysteresis : Hysteresis);

    /// <summary>Distance from a point to the nearest point of a 32^3 region.</summary>
    public static float DistanceToRegion(float x, float y, float z, int regionX, int regionY, int regionZ)
    {
        static float Gap(float point, int region) =>
            MathF.Max(0f, MathF.Max(region * 32f - point, point - (region * 32f + 32f)));
        float dx = Gap(x, regionX), dy = Gap(y, regionY), dz = Gap(z, regionZ);
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// The smallest view radius (chunks) that still contains a chunk at this offset:
    /// a radius one less drops it, matching the streaming range test.
    /// </summary>
    public static int ChunkRadius(int dx, int dy, int dz) =>
        Math.Max((int)Math.Ceiling(Math.Sqrt((double)dx * dx + (double)dz * dz)), Math.Abs(dy));
}

/// <summary>The view radius left after the renderer had to drop chunks for lack of GPU memory.</summary>
internal static class GpuViewCap
{
    private static int _radius = int.MaxValue;
    public static int Radius => Volatile.Read(ref _radius);
    public static int Clamp(int radiusChunks) => Math.Min(radiusChunks, Radius);

    /// <summary>True when the radius became smaller.</summary>
    public static bool Lower(int radiusChunks)
    {
        int current;
        do
        {
            current = Volatile.Read(ref _radius);
            if (radiusChunks >= current) return false;
        }
        while (Interlocked.CompareExchange(ref _radius, radiusChunks, current) != current);
        return true;
    }

    /// <summary>The world or the chosen view distance changed: try the full radius again.</summary>
    public static void Reset() => Volatile.Write(ref _radius, int.MaxValue);
}
