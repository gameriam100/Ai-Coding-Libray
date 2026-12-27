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

/// <summary>What a frame is for, which decides how much quality it may give up.</summary>
internal enum FrameKind
{
    /// <summary>A single picture, or the one after things settled: full quality.</summary>
    Quiet,
    /// <summary>Frames keep coming: camera motion, edits, loading, particles.</summary>
    Busy,
    /// <summary>Nothing but the drifting sky, at its own low rate.</summary>
    Sky
}

internal readonly record struct FramePlan(bool Draw, int WaitMilliseconds, bool InMotion,
    FrameKind Kind = FrameKind.Quiet);

/// <summary>
/// Decides when a frame is worth drawing. An idle editor draws nothing; a drifting
/// sky is capped at a low rate; a full picture is drawn once things are quiet again.
/// </summary>
internal sealed class FramePlanner
{
    public const int MotionHoldMilliseconds = 180;
    // Longer than the gap between preview updates under a moving pointer.
    public const int ContentHoldMilliseconds = 400;
    private const int StalledRetryMilliseconds = 100;
    private const int MaximumWaitMilliseconds = 100;

    private long _lastCameraChange = long.MinValue / 2;
    private long _lastContentChange = long.MinValue / 2;
    private long _lastDraw = long.MinValue / 2;
    // When the current quiet stretch was first seen; null while work keeps arriving.
    private long? _idleSince = long.MinValue / 2;
    private FrameKind _planned;
    private bool _restoreDue;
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
        bool work = demand.Continuous || demand.SnapshotChanged || demand.CameraChanged || demand.Invalidated ||
            demand.Initializing || demand.Particles || demand.GpuWork;
        // Judged by what the loop saw, not by time between frames: a slow machine that
        // finds new work every time is still in a stream.
        bool wasQuiet = _idleSince is long since && nowMilliseconds - since >= ContentHoldMilliseconds;
        if (work)
        {
            _idleSince = null;
            if (!demand.CameraChanged) _lastContentChange = nowMilliseconds;
        }
        else _idleSince ??= nowMilliseconds;

        if (demand.Continuous || demand.SnapshotChanged || demand.Invalidated ||
            demand.Initializing || demand.Particles || (demand.GpuWork && !_gpuStalled))
            return Draw(inMotion || !wasQuiet ? FrameKind.Busy : FrameKind.Quiet);

        bool streaming = !(_idleSince is long idle && nowMilliseconds - idle >= ContentHoldMilliseconds);
        FrameKind drift = inMotion || streaming ? FrameKind.Busy : FrameKind.Sky;
        long wait = MaximumWaitMilliseconds;
        if (demand.GpuWork)
        {
            // Uploads the GPU budget refuses must not spin the GPU at full rate.
            if (sinceDraw >= StalledRetryMilliseconds) return Draw(FrameKind.Busy);
            wait = Math.Min(wait, StalledRetryMilliseconds - sinceDraw);
        }
        if (_restoreDue)
        {
            long hold = Math.Max(_lastCameraChange + MotionHoldMilliseconds,
                _lastContentChange + ContentHoldMilliseconds) - nowMilliseconds;
            if (hold <= 0) return Draw(demand.SkySpeed != 0 ? FrameKind.Sky : FrameKind.Quiet);
            wait = Math.Min(wait, hold);
        }
        int skyRate = SkyFramesPerSecond(demand.SkySpeed);
        if (skyRate > 0)
        {
            long interval = 1000 / skyRate;
            if (sinceDraw >= interval) return Draw(drift);
            wait = Math.Min(wait, interval - sinceDraw);
        }
        return new(false, (int)Math.Max(1, wait), inMotion);

        FramePlan Draw(FrameKind kind)
        {
            _planned = kind;
            return new(true, 0, inMotion, kind);
        }
    }

    /// <param name="reduced">The frame was drawn below full resolution or distance.</param>
    public void Drawn(long nowMilliseconds, bool reduced, bool gpuMadeNoProgress)
    {
        _lastDraw = nowMilliseconds;
        // A reduced sky drift is as good as it gets; redrawing it would only spin.
        _restoreDue = reduced && _planned == FrameKind.Busy;
        _gpuStalled = gpuMadeNoProgress;
    }
}

/// <summary>
/// Picks the render scale while frames keep coming. Auto starts at full resolution
/// and steps down only when measured GPU time misses the target.
/// </summary>
internal sealed class ResolutionController
{
    private static readonly float[] Steps = [1f, 0.85f, 0.75f, 0.6f, 0.5f, 0.35f];
    private const int SlowSamplesToDrop = 3;
    private const int FastSamplesToRise = 30;
    private const int MostFastSamplesToRise = 240;

    private int _step;
    private int _slow;
    private int _fast;
    private int _riseNeeded = FastSamplesToRise;
    private int _sinceRise = int.MaxValue / 2;

    /// <summary>GPU milliseconds a frame may cost at the given frame cap (0 = uncapped).</summary>
    public static double TargetGpuMilliseconds(int frameRateLimit, int gpuLimitPercent = 0) =>
        1000.0 / (frameRateLimit <= 0 ? 60 : Math.Min(frameRateLimit, 60)) * GpuBudget.Share(gpuLimitPercent);

    /// <summary>The scale Auto draws with right now.</summary>
    public float Current(float staticScale, float floor) =>
        Math.Min(staticScale, Math.Max(Steps[_step], floor));

    /// <param name="motionPercent">0 = Auto, otherwise a fixed percentage for camera motion.</param>
    public float Scale(int motionPercent, float staticScale, float floor, FrameKind kind, bool inMotion)
    {
        if (kind == FrameKind.Quiet) return staticScale;
        if (motionPercent == 0) return Current(staticScale, floor);
        return inMotion ? Math.Min(staticScale, motionPercent / 100f) : staticScale;
    }

    /// <param name="sampleScale">The scale the measured frame was drawn with; timer
    /// results arrive late, so those of an older scale are ignored.</param>
    public void Observe(double gpuMilliseconds, float sampleScale, double targetMilliseconds,
        float staticScale, float floor)
    {
        float current = Current(staticScale, floor);
        if (!(gpuMilliseconds > 0) || targetMilliseconds <= 0 || Math.Abs(sampleScale - current) > 0.001f) return;
        if (_sinceRise < int.MaxValue / 2) _sinceRise++;
        if (gpuMilliseconds > targetMilliseconds * 1.1)
        {
            _fast = 0;
            if (++_slow < SlowSamplesToDrop || current <= floor) return;
            while (_step < Steps.Length - 1 && Math.Max(Steps[_step], floor) >= current) _step++;
            _slow = 0;
            // The last rise did not hold: ask for more proof next time, so it cannot pump.
            _riseNeeded = _sinceRise < 2 * _riseNeeded
                ? Math.Min(MostFastSamplesToRise, _riseNeeded * 2)
                : FastSamplesToRise;
            return;
        }

        _slow = 0;
        if (_step == 0) return;
        // Cost grows with the pixel count; rise only if the next step would still fit.
        double ratio = Math.Min(staticScale, Math.Max(Steps[_step - 1], floor)) / current;
        if (gpuMilliseconds * ratio * ratio >= targetMilliseconds * 0.85) { _fast = 0; return; }
        if (++_fast < _riseNeeded) return;
        _step--;
        _fast = 0;
        _sinceRise = 0;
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
