namespace VoxelForge.Native;

/// <summary>
/// Triggers only after freeze-level stalls while VoxelForge is actively expected to render.
/// It never edits saved/user-selected settings; the caller applies temporary frame overrides.
/// </summary>
internal sealed class EmergencyPerformanceGuard
{
    private const double SevereFrameIntervalMilliseconds = 1000.0;
    private const double SingleFreezeMilliseconds = 3000.0;
    private const double ResetStreakBelowMilliseconds = 500.0;
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(12);

    private int _severeStallCount;
    private long _lastSevereStallTimestamp;
    private bool _isActive;

    public bool IsActive => _isActive;
    public string ActivationReason { get; private set; } = "Not activated";

    public bool Observe(in RenderFrameMetrics metrics, bool activeRenderWorkExpected)
    {
        if (_isActive)
            return false;
        if (!activeRenderWorkExpected)
        {
            _severeStallCount = 0;
            _lastSevereStallTimestamp = 0;
            return false;
        }

        double callbackInterval = metrics.FrameCallbackIntervalMilliseconds;
        double renderCpu = metrics.CpuMilliseconds;
        double renderGpu = metrics.GpuSamplesCompleted > 0 ? metrics.GpuMilliseconds : 0;
        double worstMeasured = Math.Max(callbackInterval, Math.Max(renderCpu, renderGpu));

        if (renderCpu >= SingleFreezeMilliseconds || renderGpu >= SingleFreezeMilliseconds ||
            callbackInterval >= SingleFreezeMilliseconds)
        {
            return Activate($"A single active render stall exceeded {worstMeasured:0} ms.");
        }

        if (worstMeasured < ResetStreakBelowMilliseconds)
        {
            _severeStallCount = 0;
            _lastSevereStallTimestamp = 0;
            return false;
        }

        if (worstMeasured < SevereFrameIntervalMilliseconds)
            return false;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long windowTicks = (long)(StallWindow.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        if (_lastSevereStallTimestamp == 0 || now - _lastSevereStallTimestamp > windowTicks)
            _severeStallCount = 1;
        else
            _severeStallCount++;

        _lastSevereStallTimestamp = now;
        if (_severeStallCount >= 2)
            return Activate($"Two active render stalls of at least 1,000 ms occurred within {StallWindow.TotalSeconds:0} seconds.");

        return false;
    }

    public void Reset()
    {
        _isActive = false;
        _severeStallCount = 0;
        _lastSevereStallTimestamp = 0;
        ActivationReason = "Manually reset";
    }

    private bool Activate(string reason)
    {
        _isActive = true;
        ActivationReason = reason;
        return true;
    }
}
