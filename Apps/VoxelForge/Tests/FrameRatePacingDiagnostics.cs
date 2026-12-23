namespace VoxelForge.Native;

internal static class FrameRatePacingDiagnostics
{
    public static void RunAll()
    {
        const long frequency = 10_000_000;
        long at30 = FrameRatePacing.GetFrameIntervalTicks(30, frequency);
        long at50 = FrameRatePacing.GetFrameIntervalTicks(50, frequency);
        long at60 = FrameRatePacing.GetFrameIntervalTicks(60, frequency);
        long at24 = FrameRatePacing.GetFrameIntervalTicks(24, frequency);
        long at120 = FrameRatePacing.GetFrameIntervalTicks(120, frequency);
        long at128 = FrameRatePacing.GetFrameIntervalTicks(128, frequency);
        if (at24 <= at30 || at30 <= at50 || at50 <= at60 ||
            at60 <= at120 || at120 <= at128)
            throw new InvalidOperationException("24, 30, 50, 60, 120, and 128 FPS must use distinct frame intervals.");
        if (FrameRatePacing.GetFrameIntervalTicks(0, frequency) != 0)
            throw new InvalidOperationException("Uncapped mode must not schedule a frame delay.");

        static bool NearTarget(long interval, long frequency, double target) =>
            Math.Abs(frequency / (double)interval - target) < 0.01;
        if (!NearTarget(at24, frequency, 24) ||
            !NearTarget(at30, frequency, 30) ||
            !NearTarget(at50, frequency, 50) ||
            !NearTarget(at60, frequency, 60) ||
            !NearTarget(at120, frequency, 120) ||
            !NearTarget(at128, frequency, 128))
            throw new InvalidOperationException("Frame intervals do not match their requested FPS targets.");

        if (FrameRatePacing.AdvanceDeadline(100, 10, 105) != 110)
            throw new InvalidOperationException("Frame pacing did not preserve the next scheduled deadline.");
        if (FrameRatePacing.AdvanceDeadline(100, 10, 125) != 125)
            throw new InvalidOperationException("Frame pacing did not recover from a missed deadline.");
        if (FrameRatePacing.AdvanceDeadline(100, 0, 125) != 125)
            throw new InvalidOperationException("Uncapped mode should advance without a scheduled delay.");

        long waitDueTime = FrameRatePacing.GetWaitableTimerDueTime100Nanoseconds(
            remainingStopwatchTicks: 166_670, stopwatchFrequency: frequency, spinThresholdTicks: 5_000);
        if (waitDueTime != -161_670)
            throw new InvalidOperationException("The high-resolution timer should leave the final spin window.");
        if (FrameRatePacing.GetWaitableTimerDueTime100Nanoseconds(5_000, frequency, 5_000) != 0)
            throw new InvalidOperationException("The waitable timer should not wait inside the final spin window.");
    }
}
