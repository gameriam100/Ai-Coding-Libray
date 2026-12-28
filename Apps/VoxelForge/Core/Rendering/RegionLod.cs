namespace VoxelForge.Native;

internal enum FarLodPressure { Normal, High, Critical }

/// <summary>
/// Rules for swapping one 16^3 chunk between its original mesh (level 0) and its independent
/// far meshes (1 = blocks, 2 = cubes of 2x2x2 blocks, 3 = cubes of 4x4x4).
/// </summary>
internal static class RegionLod
{
    public const float Hysteresis = 8f;
    public const float MinimumDistance = 48f;
    public const float MaximumDistance = 224f;
    public const int Levels = 3;

    /// <summary>Only a build from the region's current snapshot may replace its visible mesh.</summary>
    public static bool CanPublishBuild(long builtRevision, long currentRevision) =>
        builtRevision == currentRevision;

    /// <summary>Retry a failed build only after its input or available GPU capacity changes.</summary>
    public static bool CanRetryFailedBuild(long failedRevision, long currentRevision,
        long refusedAtCapacityEpoch, long currentCapacityEpoch) =>
        failedRevision != currentRevision || refusedAtCapacityEpoch != currentCapacityEpoch;

    /// <summary>
    /// Blocks from the camera beyond which a region is drawn as one mesh: where a
    /// block is about 11 pixels wide, scaled by the hardware tier and never nearer than
    /// the minimum (weak machines would otherwise swap while blocks are still large).
    /// A microvoxel is then about a pixel.
    /// </summary>
    public static float SwitchDistance(double renderWidth, double horizontalFov, double tierScale)
    {
        double tangent = Math.Tan(Math.Clamp(horizontalFov, 0.05, Math.PI - 0.05) * 0.5);
        double distance = Math.Clamp(renderWidth / (22.0 * tangent), MinimumDistance, MaximumDistance) * tierScale;
        return (float)Math.Max(MinimumDistance, distance);
    }

    /// <summary>
    /// Where a level starts: 6 and 12 times the block level's distance, where its cubes are
    /// about 5 pixels wide.
    /// </summary>
    public static float Threshold(int level, float switchDistance) =>
        switchDistance * (1 << Math.Max(0, level - 1));

    /// <summary>First resident far mesh that can safely replace an absent chunk fallback.</summary>
    public static int FirstDrawableLevel(bool level1Ready, bool level2Ready, bool level3Ready) =>
        level1Ready ? 1 : level2Ready ? 2 : level3Ready ? 3 : 0;

    /// <summary>Blocks per cube edge of a far level: full blocks, then 2^3, then 4^3.</summary>
    public static int CubeSize(int level) => level <= 1 ? 1 : 1 << (level - 1);

    /// <summary>A chunk keeps its current level inside the hysteresis band.</summary>
    public static int Level(int current, float distance, float switchDistance)
    {
        int level = 0;
        for (int k = 1; k <= Levels && switchDistance > 0f; k++)
            if (distance > Threshold(k, switchDistance) + (current >= k ? -Hysteresis : Hysteresis)) level = k;
        return level;
    }

    /// <summary>
    /// The level a chunk should show. A chunk with far data only forces a far mesh; such a
    /// mesh does not count for the hysteresis, so a near chunk goes back to its fallback mesh.
    /// </summary>
    /// <param name="forced">The last result's value for this region.</param>
    public static (int Level, bool Forced) Wanted(int shown, bool forced, float distance, float switchDistance,
        bool farOnly)
    {
        int level = Level(forced ? 0 : shown, distance, switchDistance);
        forced = level == 0 && (farOnly || (forced && shown > 0));
        return (farOnly ? Math.Max(level, 1) : level, forced);
    }

    /// <summary>Distance from a point to the nearest point of a 32^3 region.</summary>
    public static float DistanceToRegion(float x, float y, float z, int regionX, int regionY, int regionZ)
    {
        static float Gap(float point, int region) =>
            MathF.Max(0f, MathF.Max(region * 32f - point, point - (region * 32f + 32f)));
        float dx = Gap(x, regionX), dy = Gap(y, regionY), dz = Gap(z, regionZ);
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>Distance from a point to the nearest point of one 16^3 chunk.</summary>
    public static float DistanceToChunk(float x, float y, float z, int chunkX, int chunkY, int chunkZ)
    {
        static float Gap(float point, int chunk) =>
            MathF.Max(0f, MathF.Max(chunk * 16f - point, point - (chunk * 16f + 16f)));
        float dx = Gap(x, chunkX), dy = Gap(y, chunkY), dz = Gap(z, chunkZ);
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// Moves far LOD transitions closer as live GPU pressure rises. The base distance is
    /// already hardware-tier adjusted by the renderer; utilization adds a runtime signal.
    /// </summary>
    public static float AdaptiveSwitchDistance(float baseDistance, FarLodPressure pressure,
        long gpuUsedBytes, long gpuCapacityBytes)
    {
        if (baseDistance <= 0f) return 0f;
        float scale = pressure switch
        {
            FarLodPressure.Critical => 0.65f,
            FarLodPressure.High => 0.82f,
            _ => 1f
        };
        float utilization = gpuCapacityBytes > 0
            ? Math.Clamp(gpuUsedBytes / (float)gpuCapacityBytes, 0f, 1f) : 0f;
        if (utilization >= 0.90f) scale = Math.Min(scale, 0.65f);
        else if (utilization >= 0.80f) scale = Math.Min(scale, 0.78f);
        else if (utilization >= 0.70f) scale = Math.Min(scale, 0.90f);
        return Math.Max(Math.Min(MinimumDistance, baseDistance), baseDistance * scale);
    }

    /// <summary>
    /// True when part of the region lies beyond where the dot dissolve starts, so it must be
    /// drawn with the shader that can discard.
    /// </summary>
    public static bool TouchesEdge(float x, float y, float z, int regionX, int regionY, int regionZ,
        float horizontalStart, float verticalStart)
    {
        static float Reach(float point, int region) =>
            MathF.Max(MathF.Abs(point - region * 32f), MathF.Abs(point - (region * 32f + 32f)));
        float dx = Reach(x, regionX), dz = Reach(z, regionZ);
        return dx * dx + dz * dz > horizontalStart * horizontalStart || Reach(y, regionY) > verticalStart;
    }

    /// <summary>
    /// The smallest view radius (chunks) that still contains a chunk at this offset:
    /// a radius one less drops it, matching the streaming range test.
    /// </summary>
    public static int ChunkRadius(int dx, int dy, int dz) =>
        Math.Max((int)Math.Ceiling(Math.Sqrt((double)dx * dx + (double)dz * dz)), Math.Abs(dy));
}

/// <summary>
/// The per-chunk cross-dissolve between two levels. The 16 dot values of the edge pattern are split:
/// the incoming level shows the dots below the step, the outgoing one the rest, so together
/// they cover every pixel once.
/// </summary>
internal static class RegionFade
{
    public const int Steps = 16;
    public const double Milliseconds = 250;
    private const int Incoming = 32;

    public static int Step(double elapsedMilliseconds) =>
        Math.Clamp((int)(elapsedMilliseconds / Milliseconds * Steps), 0, Steps);

    /// <summary>The value the shaders take; 0 draws everything.</summary>
    public static int Code(bool incoming, int step) => incoming ? Incoming | step : step;

    /// <summary>CPU form of the shader test for dot value 0..15.</summary>
    public static bool Keeps(int code, int dot) => code == 0 || (code >= Incoming) == (dot < (code & 31));
}

/// <summary>Which level a chunk shows, and the one it is dissolving from.</summary>
internal sealed class LevelSwap
{
    private double _started;

    /// <summary>The level shown; while swapping, the one coming in.</summary>
    public int Level { get; private set; }
    /// <summary>The level going out, or -1.</summary>
    public int From { get; private set; } = -1;
    public bool Swapping => From >= 0;

    public int Step(double now) => RegionFade.Step(now - _started);

    /// <param name="ready">The wanted level can be drawn now.</param>
    public void Update(int wanted, bool ready, double now)
    {
        if (Swapping && Step(now) >= RegionFade.Steps) From = -1;
        if (Swapping || wanted == Level || !ready) return;
        (From, Level, _started) = (Level, wanted, now);
    }

    /// <summary>The far mesh is gone: back to the chunks at once.</summary>
    public void Drop() => (Level, From) = (0, -1);
}

/// <summary>The view radius left after the renderer had to drop chunks for lack of GPU memory.</summary>
internal static class GpuViewCap
{
    private static int _radius = int.MaxValue;
    public static int Radius => Volatile.Read(ref _radius);
    public static int Clamp(int radiusChunks) => Math.Min(radiusChunks, Radius);

    private static int _shortage;
    /// <summary>What ran out when something in view was last dropped.</summary>
    public static GpuShortage Shortage
    {
        get => (GpuShortage)Volatile.Read(ref _shortage);
        set => Volatile.Write(ref _shortage, (int)value);
    }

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

    /// <summary>There is room again. Does nothing when the radius was lowered meanwhile.</summary>
    /// <param name="from">The radius the caller decided from.</param>
    public static bool Raise(int from, int to) =>
        to > from && Interlocked.CompareExchange(ref _radius, to, from) == from;

    /// <summary>The world or the chosen view distance changed: try the full radius again.</summary>
    public static void Reset() => Volatile.Write(ref _radius, int.MaxValue);
}
