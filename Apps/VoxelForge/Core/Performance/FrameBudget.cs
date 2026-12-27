namespace VoxelForge.Native;

/// <summary>
/// The GPU limit: how long one frame keeps the next one waiting, so that the app's GPU
/// time never exceeds its share of the wall time.
/// </summary>
internal static class GpuBudget
{
    // Headroom kept free when the limit is off (or set above it).
    private const double DefaultShare = 0.75;
    // A single stall (shader compile, driver hiccup) must not freeze the view for seconds.
    private const double LongestCountedMilliseconds = 1000;

    /// <summary>Share of a frame interval the picture may cost before quality is lowered.</summary>
    public static double Share(int limitPercent) =>
        limitPercent > 0 ? Math.Min(limitPercent / 100.0, DefaultShare) : DefaultShare;

    /// <summary>Ticks after a frame's start before which the next one may not begin; 0 = no wait.</summary>
    public static long MinimumFrameTicks(double gpuMilliseconds, int limitPercent, long ticksPerSecond)
    {
        if (limitPercent <= 0 || limitPercent >= 100 || !(gpuMilliseconds > 0)) return 0;
        double milliseconds = Math.Min(gpuMilliseconds, LongestCountedMilliseconds) * 100.0 / limitPercent;
        return (long)Math.Ceiling(milliseconds * ticksPerSecond / 1000.0);
    }
}

internal static class FenceWait
{
    /// <summary>Asks until the fence answers or the caller gives up.</summary>
    /// <param name="poll">Null while pending, else whether it passed.</param>
    /// <returns>True only when it passed; otherwise the work may still be running.</returns>
    public static bool Until(Func<bool?> poll, Func<bool> giveUp, Action pause)
    {
        while (!giveUp())
        {
            if (poll() is bool passed) return passed;
            pause();
        }
        return false;
    }
}

/// <summary>
/// Last resort when the lowest resolution still cannot hold about 25 frames a second:
/// draws a shorter distance, step by step, and gives it back once there is room.
/// Only drawing is cut; loaded chunks stay in memory.
/// </summary>
internal sealed class DrawDistanceController
{
    public const double FrameMilliseconds = 40; // 25 fps
    /// <summary>Always holds the camera's own chunk and the ring around it.</summary>
    public const double MinimumBlocks = 48;

    private static readonly double[] Factors = [1.0, 0.8, 0.65, 0.5, 0.4, 0.3, 0.2];
    private const int SlowFramesToCut = 6;
    private const long SlowMillisecondsToCut = 500;
    private const int CalmFramesToGrow = 10;
    private const long ShortestCalmMilliseconds = 2000;
    private const long LongestCalmMilliseconds = 32000;
    // The cut frees less than this: growing back has to leave room.
    private const double GrowBelowLoad = 0.8;

    private int _slow;
    private int _calm;
    private long _slowSince;
    private long _calmSince;
    private long _lastGrow = long.MinValue / 2;
    private long _calmNeeded = ShortestCalmMilliseconds;

    public int Step { get; private set; }

    /// <summary>
    /// True while a cut distance has to come back before resolution rises. Not while the
    /// processor alone keeps it cut: then the picture may sharpen, it costs no distance.
    /// </summary>
    public bool ComesBackFirst(double cpuMilliseconds) => Step > 0 && FitsOneStepUp(cpuMilliseconds / FrameMilliseconds);

    // Cost grows roughly with the area drawn.
    private bool FitsOneStepUp(double load)
    {
        double ratio = Factors[Step - 1] / Factors[Step];
        return load * ratio * ratio < GrowBelowLoad;
    }

    /// <summary>
    /// How full a frame is against 25 fps; over 1 is too slow. A slow GPU only counts
    /// once resolution cannot be lowered any further.
    /// </summary>
    public static double Load(double cpuMilliseconds, double gpuMilliseconds, int gpuLimitPercent,
        bool resolutionAtFloor)
    {
        double cpu = cpuMilliseconds / FrameMilliseconds;
        double share = gpuLimitPercent > 0 ? Math.Min(gpuLimitPercent / 100.0, 1.0) : 1.0;
        double gpu = resolutionAtFloor ? gpuMilliseconds / (FrameMilliseconds * share) : 0;
        return Math.Max(cpu, gpu);
    }

    /// <summary>The distance to draw: <paramref name="distance"/> itself while nothing is cut.</summary>
    public double Cap(double distance, double minimum) =>
        Step == 0 ? distance : Math.Min(distance, Math.Max(minimum, distance * Factors[Step]));

    /// <param name="load">See <see cref="Load"/>.</param>
    /// <param name="sampleStep">The step the measured frame was drawn with; older ones are ignored.</param>
    /// <param name="canShrink">False once the measured frame was already at the minimum.</param>
    public void Observe(double load, int sampleStep, bool canShrink, long nowMilliseconds)
    {
        if (sampleStep != Step) return;
        if (load > 1)
        {
            _calm = 0;
            if (_slow++ == 0) _slowSince = nowMilliseconds;
            if (_slow < SlowFramesToCut || nowMilliseconds - _slowSince < SlowMillisecondsToCut ||
                !canShrink || Step >= Factors.Length - 1) return;
            Step++;
            _slow = 0;
            // Growing back did not last: wait longer before the next try.
            _calmNeeded = nowMilliseconds - _lastGrow < 2 * _calmNeeded
                ? Math.Min(LongestCalmMilliseconds, _calmNeeded * 2)
                : ShortestCalmMilliseconds;
            return;
        }

        _slow = 0;
        if (Step == 0) return;
        if (!FitsOneStepUp(load)) { _calm = 0; return; }
        if (_calm++ == 0) _calmSince = nowMilliseconds;
        if (_calm < CalmFramesToGrow || nowMilliseconds - _calmSince < _calmNeeded) return;
        Step--;
        _calm = 0;
        _lastGrow = nowMilliseconds;
    }
}
