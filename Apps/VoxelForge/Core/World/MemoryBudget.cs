using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VoxelForge.Native;

internal enum MemoryPressure { Normal, High, Critical }

internal static class MemoryBudget
{
    private const long Mb = 1024L * 1024L;
    private static long _totalLimitBytes = 2L * 1024L * Mb;
    public static long TotalLimitBytes => Interlocked.Read(ref _totalLimitBytes);
    private static long _gpuLimitBytes = 544L * Mb;
    public static long GpuLimitBytes => Interlocked.Read(ref _gpuLimitBytes);
    private const long GpuBaselineBytes = 96L * Mb;
    private const long ChunkReserveBytes = 4L * Mb;
    private static long _highBytes = 1720L * Mb;
    private static long _criticalBytes = 1880L * Mb;
    private static long _resumeBytes = 1560L * Mb;
    private static long _managedHeapSoftLimitBytes = 896L * Mb;
    public static long ManagedHeapSoftLimitBytes => Interlocked.Read(ref _managedHeapSoftLimitBytes);
    private static long _managedHeapHighBytes = 768L * Mb;
    private static long _managedHeapResumeBytes = 704L * Mb;
    private const long HighAvailableBytes = 192L * Mb;
    private const long CriticalAvailableBytes = 96L * Mb;
    private const long ResumeAvailableBytes = 256L * Mb;
    private const long SampleIntervalMilliseconds = 500;
    private const int CooldownSamples = 3;
    private const int RecoverSamples = 10;
    private const int MaxRadiusReduction = 8;

    private static int _maxMeshWorkers = 2;
    private static int _normalLoadsInFlight = 8;
    public static int MaxMeshWorkers => Volatile.Read(ref _maxMeshWorkers);

    /// <summary>Applies the limits that depend on the machine rather than on a preset.</summary>
    public static void ConfigureHardwareLimits(int meshWorkers, int loadsInFlight, long gpuLimitBytes)
    {
        Volatile.Write(ref _maxMeshWorkers, Math.Max(1, meshWorkers));
        Volatile.Write(ref _normalLoadsInFlight, Math.Max(1, loadsInFlight));
        Interlocked.Exchange(ref _gpuLimitBytes, gpuLimitBytes);
    }

    public static void ConfigureMemoryLimit(int gigabytes)
    {
        int selected = Math.Clamp(gigabytes, 1, 2);
        long total = selected * 1024L * Mb;
        Interlocked.Exchange(ref _totalLimitBytes, total);
        Interlocked.Exchange(ref _highBytes, total * 84 / 100);
        Interlocked.Exchange(ref _criticalBytes, total * 92 / 100);
        Interlocked.Exchange(ref _resumeBytes, total * 76 / 100);
        Interlocked.Exchange(ref _managedHeapSoftLimitBytes, total * 44 / 100);
        Interlocked.Exchange(ref _managedHeapHighBytes, total * 38 / 100);
        Interlocked.Exchange(ref _managedHeapResumeBytes, total * 34 / 100);
    }

    private static readonly Process CurrentProcess = Process.GetCurrentProcess();
    private static long _gpuBytes = GpuBaselineBytes;
    private static long _processBytes;
    private static long _managedHeapBytes;
    private static long _availablePhysicalBytes;
    private static long _lastSampleTimestamp;
    private static int _sampling;
    private static int _pressure;
    private static int _radiusReduction;
    private static int _cooldown;
    private static int _calmSamples;
    private static int _gpuRefusals;
    private static int _gpuRefusalStreak;
    private static long _gpuRefusalEvents;
    private static long _gpuRefusedBytes;

    public static MemoryPressure Pressure => (MemoryPressure)Volatile.Read(ref _pressure);
    public static long GpuBytes => Interlocked.Read(ref _gpuBytes);
    public static long ProcessBytes => Interlocked.Read(ref _processBytes);
    public static long ManagedHeapBytes => Interlocked.Read(ref _managedHeapBytes);
    public static long AvailablePhysicalBytes => Interlocked.Read(ref _availablePhysicalBytes);
    public static long TotalBytes => ProcessBytes + GpuBytes;
    public static long GpuRefusalEvents => Interlocked.Read(ref _gpuRefusalEvents);
    public static long GpuRefusedBytes => Interlocked.Read(ref _gpuRefusedBytes);

    public static int MaxLoadsInFlight => Pressure switch
    {
        MemoryPressure.Normal => Volatile.Read(ref _normalLoadsInFlight),
        MemoryPressure.High => 2,
        _ => 1
    };

    public static int RetentionBufferChunks =>
        Pressure == MemoryPressure.Normal && GpuRadiusCap == int.MaxValue ? 1 : 0;

    /// <summary>View radius in chunks that fits in GPU memory; int.MaxValue while everything fits.</summary>
    public static int GpuRadiusCap => GpuViewCap.Radius;

    /// <summary>The driver refused memory: stop growing beyond what is allocated now.</summary>
    public static void NoteGpuOutOfMemory() => Interlocked.Exchange(ref _gpuLimitBytes, GpuBytes);

    public static float MaxRenderScale => Pressure switch
    {
        MemoryPressure.Normal => 1.0f,
        MemoryPressure.High => 0.75f,
        _ => 0.5f
    };

    public static int ClampSamples(int requestedSamples) => Math.Clamp(requestedSamples, 0, 8);

    public static int ClampRadius(int radiusChunks, int minimumChunks) =>
        Math.Max(minimumChunks, GpuViewCap.Clamp(radiusChunks - Volatile.Read(ref _radiusReduction)));

    public static bool CanAdmitChunk() =>
        Pressure == MemoryPressure.Normal &&
        TotalBytes + ChunkReserveBytes <= Interlocked.Read(ref _highBytes) &&
        ManagedHeapBytes < Interlocked.Read(ref _managedHeapHighBytes) &&
        (AvailablePhysicalBytes == 0 || AvailablePhysicalBytes >= HighAvailableBytes);

    public static void AddGpu(long deltaBytes) => Interlocked.Add(ref _gpuBytes, deltaBytes);

    public static void NoteGpuRefusal(long refusedBytes = 0)
    {
        if (refusedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(refusedBytes));
        Interlocked.Increment(ref _gpuRefusals);
        Interlocked.Increment(ref _gpuRefusalEvents);
        if (refusedBytes > 0)
            Interlocked.Add(ref _gpuRefusedBytes, refusedBytes);
    }

    /// <summary>The pressure level or the view radius changed. Raised on a worker thread.</summary>
    public static event Action? Changed;
    private static System.Threading.Timer? _recoveryTimer;

    public static void Sample()
    {
        // This method is called from chunk visibility updates, including the render
        // callback. Queue the expensive process/system query so it never blocks that path.
        if (Interlocked.CompareExchange(ref _sampling, 1, 0) != 0) return;

        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastSampleTimestamp);
        if (last != 0 && (now - last) * 1000 / Stopwatch.Frequency < SampleIntervalMilliseconds)
        {
            Volatile.Write(ref _sampling, 0);
            return;
        }

        Interlocked.Exchange(ref _lastSampleTimestamp, now);
        if (!ThreadPool.QueueUserWorkItem(static _ => SampleCore()))
            Volatile.Write(ref _sampling, 0);
    }

    private static void SampleCore()
    {
        try
        {
            CurrentProcess.Refresh();
            Interlocked.Exchange(ref _processBytes, CurrentProcess.PrivateMemorySize64);
            Interlocked.Exchange(ref _managedHeapBytes, GC.GetTotalMemory(false));
            MemoryStatusEx memory = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref memory))
                Interlocked.Exchange(ref _availablePhysicalBytes, (long)Math.Min(memory.AvailablePhysical, (ulong)long.MaxValue));

            MemoryPressure next = Classify();
            MemoryPressure previous = (MemoryPressure)Interlocked.Exchange(ref _pressure, (int)next);
            int reduction = Volatile.Read(ref _radiusReduction);
            AdjustRadius(next);
            // Recovery must be noticed even when nothing moves or loads any more.
            if (next != MemoryPressure.Normal || Volatile.Read(ref _radiusReduction) > 0)
            {
                _recoveryTimer ??= new System.Threading.Timer(static _ => Sample());
                _recoveryTimer.Change(SampleIntervalMilliseconds + 20, Timeout.Infinite);
            }
            if (next != previous || Volatile.Read(ref _radiusReduction) != reduction) Changed?.Invoke();
        }
        catch (Exception)
        {
            // Keep the last valid sample if an OS/process query fails.
        }
        finally
        {
            Volatile.Write(ref _sampling, 0);
        }
    }

    private static MemoryPressure Classify()
    {
        long total = TotalBytes;
        long available = AvailablePhysicalBytes;
        long managedHeap = ManagedHeapBytes;
        int gpuRefusals = Interlocked.Exchange(ref _gpuRefusals, 0);
        int gpuRefusalStreak = gpuRefusals > 0
            ? Interlocked.Increment(ref _gpuRefusalStreak)
            : Interlocked.Exchange(ref _gpuRefusalStreak, 0);
        if (total >= Interlocked.Read(ref _criticalBytes) || total >= TotalLimitBytes ||
            (available > 0 && available < CriticalAvailableBytes) ||
            gpuRefusalStreak >= 2)
            return MemoryPressure.Critical;
        // A single transient allocation refusal is a warning. Repeated refusals in
        // consecutive sampling windows indicate sustained GPU-budget saturation and trigger
        // the existing bounded radius-reduction recovery path.
        if (gpuRefusals > 0 || managedHeap >= ManagedHeapSoftLimitBytes)
            return MemoryPressure.High;
        if (total >= Interlocked.Read(ref _highBytes) || managedHeap >= Interlocked.Read(ref _managedHeapHighBytes) ||
            (available > 0 && available < HighAvailableBytes))
            return MemoryPressure.High;
        if (Pressure != MemoryPressure.Normal &&
            (total > Interlocked.Read(ref _resumeBytes) || managedHeap > Interlocked.Read(ref _managedHeapResumeBytes) ||
             (available > 0 && available < ResumeAvailableBytes)))
            return MemoryPressure.High;
        return MemoryPressure.Normal;
    }

    private static void AdjustRadius(MemoryPressure pressure)
    {
        if (_cooldown > 0)
        {
            _cooldown--;
            return;
        }

        int reduction = Volatile.Read(ref _radiusReduction);
        if (pressure == MemoryPressure.Critical)
        {
            _calmSamples = 0;
            int next = Math.Min(MaxRadiusReduction, reduction + 2);
            if (next == reduction) return;
            Volatile.Write(ref _radiusReduction, next);
            _cooldown = CooldownSamples;
            return;
        }

        // High pressure already throttles chunk admission and in-flight loads.
        // Shrinking the visible radius here evicts meshes and causes avoidable
        // unload/rebuild churn after a transient allocation warning.
        if (pressure == MemoryPressure.High)
        {
            _calmSamples = 0;
            return;
        }

        if (reduction == 0 || TotalBytes >= Interlocked.Read(ref _resumeBytes) || ManagedHeapBytes > Interlocked.Read(ref _managedHeapResumeBytes))
        {
            _calmSamples = 0;
            return;
        }
        if (++_calmSamples < RecoverSamples) return;
        _calmSamples = 0;
        Volatile.Write(ref _radiusReduction, reduction - 1);
        _cooldown = CooldownSamples;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

}
