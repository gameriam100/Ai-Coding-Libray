namespace VoxelForge.Native;

/// <summary>Why the render thread might need a new frame.</summary>
internal readonly record struct FrameDemand(
    bool Continuous = false,
    bool SnapshotChanged = false,
    bool CameraChanged = false,
    bool Invalidated = false,
    bool Initializing = false,
    bool GpuWork = false,
    bool Particles = false,
    double SkySpeed = 0);

internal readonly record struct FramePlan(bool Draw, int WaitMilliseconds, bool InMotion);

/// <summary>
/// Decides when a frame is worth drawing. An idle editor draws nothing; a drifting
/// sky is capped at a low rate; the frame after camera motion restores full detail.
/// </summary>
internal sealed class FramePlanner
{
    public const int MotionHoldMilliseconds = 180;
    private const int StalledRetryMilliseconds = 100;
    private const int MaximumWaitMilliseconds = 100;

    private long _lastCameraChange = long.MinValue / 2;
    private long _lastDraw = long.MinValue / 2;
    private bool _reducedFrameShown;
    private bool _gpuStalled;

    public static int SkyFramesPerSecond(double speed) =>
        speed == 0 ? 0 : Math.Abs(speed) <= 1 ? 15 : 30;

    /// <summary>Passing time shows in the sky and in the sunlight and haze of the blocks.</summary>
    public static double VisibleSkySpeed(bool skyPass, bool chunkPass, double speed) =>
        skyPass || chunkPass ? speed : 0;

    public FramePlan Plan(in FrameDemand demand, long nowMilliseconds)
    {
        if (demand.CameraChanged) _lastCameraChange = nowMilliseconds;
        bool inMotion = nowMilliseconds - _lastCameraChange < MotionHoldMilliseconds;
        long sinceDraw = nowMilliseconds - _lastDraw;

        if (demand.Continuous || demand.SnapshotChanged || demand.Invalidated ||
            demand.Initializing || demand.Particles || (demand.GpuWork && !_gpuStalled))
            return new(true, 0, inMotion);

        long wait = MaximumWaitMilliseconds;
        if (demand.GpuWork)
        {
            // Uploads the GPU budget refuses must not spin the GPU at full rate.
            if (sinceDraw >= StalledRetryMilliseconds) return new(true, 0, inMotion);
            wait = Math.Min(wait, StalledRetryMilliseconds - sinceDraw);
        }
        if (_reducedFrameShown)
        {
            if (!inMotion) return new(true, 0, false);
            wait = Math.Min(wait, MotionHoldMilliseconds - (nowMilliseconds - _lastCameraChange));
        }
        int skyRate = SkyFramesPerSecond(demand.SkySpeed);
        if (skyRate > 0)
        {
            long interval = 1000 / skyRate;
            if (sinceDraw >= interval) return new(true, 0, inMotion);
            wait = Math.Min(wait, interval - sinceDraw);
        }
        return new(false, (int)Math.Max(1, wait), inMotion);
    }

    public void Drawn(long nowMilliseconds, bool reducedScale, bool gpuMadeNoProgress)
    {
        _lastDraw = nowMilliseconds;
        _reducedFrameShown = reducedScale;
        _gpuStalled = gpuMadeNoProgress;
    }
}

/// <summary>
/// Picks the render scale used while the camera moves. Auto starts at full
/// resolution and steps down only when measured GPU time misses the target.
/// </summary>
internal sealed class MotionResolutionController
{
    private static readonly float[] Steps = [1f, 0.85f, 0.75f, 0.6f, 0.5f, 0.35f];
    private const int SlowSamplesToDrop = 3;
    private const int FastSamplesToRise = 30;
    private const int SettleSamples = 4;

    private int _step;
    private int _slow;
    private int _fast;
    private int _ignore;

    /// <summary>GPU milliseconds a motion frame may cost at the given frame cap (0 = uncapped).</summary>
    public static double TargetGpuMilliseconds(int frameRateLimit) =>
        1000.0 / (frameRateLimit <= 0 ? 60 : Math.Min(frameRateLimit, 60)) * 0.75;

    /// <param name="motionPercent">0 = Auto, otherwise a fixed percentage.</param>
    public float Scale(int motionPercent, float staticScale, float floor, bool inMotion)
    {
        if (!inMotion) return staticScale;
        float wanted = motionPercent > 0 ? motionPercent / 100f : Math.Max(Steps[_step], floor);
        return Math.Min(staticScale, wanted);
    }

    /// <summary>Timer results arrive late, so the first samples of a motion are stale.</summary>
    public void MotionStarted()
    {
        _ignore = SettleSamples;
        _slow = _fast = 0;
    }

    public void Observe(double gpuMilliseconds, double targetMilliseconds, float staticScale, float floor)
    {
        if (gpuMilliseconds <= 0 || targetMilliseconds <= 0) return;
        if (_ignore > 0) { _ignore--; return; }

        float current = Math.Min(staticScale, Math.Max(Steps[_step], floor));
        if (gpuMilliseconds > targetMilliseconds * 1.1)
        {
            _fast = 0;
            if (++_slow < SlowSamplesToDrop || current <= floor) return;
            while (_step < Steps.Length - 1 && Math.Max(Steps[_step], floor) >= current) _step++;
            _slow = 0;
            _ignore = SettleSamples;
            return;
        }

        _slow = 0;
        if (_step == 0) return;
        // Cost grows with the pixel count; rise only if the next step would still fit.
        double ratio = Steps[_step - 1] / Steps[_step];
        if (gpuMilliseconds * ratio * ratio >= targetMilliseconds * 0.85) { _fast = 0; return; }
        if (++_fast < FastSamplesToRise) return;
        _step--;
        _fast = 0;
        _ignore = SettleSamples;
    }
}

internal static class FpsReading
{
    /// <summary>
    /// The rolling rate while frames keep coming, however short the waits between them;
    /// 0 once none was drawn for a second.
    /// </summary>
    public static double Shown(double rollingFps, double secondsSinceLastFrame,
        double lastIntervalMilliseconds)
    {
        if (secondsSinceLastFrame > 1.0) return 0;
        if (rollingFps > 0) return rollingFps;
        return lastIntervalMilliseconds > 0 ? 1000.0 / lastIntervalMilliseconds : 0;
    }
}

internal static class UploadTimeBudget
{
    /// <summary>At least one item always goes through so large meshes cannot starve.</summary>
    public static bool MayStartAnother(int itemsDone, double elapsedMilliseconds, double capMilliseconds) =>
        itemsDone == 0 || elapsedMilliseconds < capMilliseconds;
}
