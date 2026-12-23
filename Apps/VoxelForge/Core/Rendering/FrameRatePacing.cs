namespace VoxelForge.Native;

internal static class FrameRatePacing
{
    public static long GetFrameIntervalTicks(int targetFramesPerSecond, long stopwatchFrequency)
    {
        if (targetFramesPerSecond <= 0) return 0;
        if (stopwatchFrequency <= 0)
            throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency));

        return Math.Max(1, (stopwatchFrequency + targetFramesPerSecond / 2L) / targetFramesPerSecond);
    }

    public static long AdvanceDeadline(long scheduledDeadline, long intervalTicks, long frameEndTimestamp)
    {
        if (intervalTicks <= 0) return frameEndTimestamp;
        long nextDeadline = scheduledDeadline + intervalTicks;
        return Math.Max(nextDeadline, frameEndTimestamp);
    }

    public static long GetWaitableTimerDueTime100Nanoseconds(
        long remainingStopwatchTicks, long stopwatchFrequency, long spinThresholdTicks)
    {
        if (stopwatchFrequency <= 0)
            throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency));
        long waitTicks = remainingStopwatchTicks - Math.Max(0, spinThresholdTicks);
        if (waitTicks <= 0) return 0;
        long dueTime = (long)Math.Ceiling(
            waitTicks * 10_000_000.0 / stopwatchFrequency);
        return -Math.Max(1, dueTime);
    }
}
