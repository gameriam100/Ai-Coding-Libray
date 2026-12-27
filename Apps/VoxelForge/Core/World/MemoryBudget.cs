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
    private const long HighAvailableBytes = 192L * Mb;
    private const long CriticalAvailableBytes = 96L * Mb;
    private const long ResumeAvailableBytes = 256L * Mb;
    private const long SampleIntervalMilliseconds = 500;

    private static int _maxMeshWorkers = 2;
    private static int _normalLoadsInFlight = 8;
    public static int MaxMeshWorkers => Volatile.Read(ref _maxMeshWorkers);

    /// <summary>Applies the limits that depend on the machine rather than on a preset.</summary>
    public static void ConfigureHardwareLimits(int meshWorkers, int loadsInFlight, long gpuLimitBytes)
    {
        Volatile.Write(ref _maxMeshWorkers,
            Math.Max(CpuWorkerScheduler.MinimumWorkers(Environment.ProcessorCount), meshWorkers));
        Volatile.Write(ref _normalLoadsInFlight, Math.Max(1, loadsInFlight));
        Interlocked.Exchange(ref _gpuLimitBytes, gpuLimitBytes);
    }

    public const int MaximumGigabytes = 8;

    /// <summary>The largest RAM setting offered: half of the PC's memory, at least the old 2 GB.</summary>
    public static int MaximumGigabytesFor(long physicalBytes) =>
        (int)Math.Clamp((long)Math.Round(physicalBytes / (double)(1024L * Mb)) / 2, 2, MaximumGigabytes);

    public static void ConfigureMemoryLimit(int gigabytes)
    {
        int selected = Math.Clamp(gigabytes, 1, MaximumGigabytes);
        long total = selected * 1024L * Mb;
        Interlocked.Exchange(ref _totalLimitBytes, total);
        Changed?.Invoke(); // a smaller setting applies although nothing moves
    }

    private static readonly Process CurrentProcess = Process.GetCurrentProcess();
    private static long _gpuBytes = GpuBaselineBytes;
    private static long _processBytes;
    private static long _gpuVertexCapacity;
    private static long _gpuVertexUsed;
    private static int _gpuResidentChunks;
    private static long _managedHeapBytes;
    private static long _availablePhysicalBytes;
    private static long _lastSampleTimestamp;
    private static int _sampling;
    private static int _pressure;
    private static int _memoryRadiusCap = int.MaxValue;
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
    /// <summary>The vertex buffer as the render thread last saw it (chunk and far meshes).</summary>
    public static long GpuVertexCapacityBytes => Interlocked.Read(ref _gpuVertexCapacity);
    public static long GpuVertexUsedBytes => Interlocked.Read(ref _gpuVertexUsed);
    public static int GpuResidentChunks => Volatile.Read(ref _gpuResidentChunks);
    private static readonly object SlotSync = new();
    private static GpuSlots _gpuSlots;
    /// <summary>The slot pools as the render thread last saw them.</summary>
    public static GpuSlots GpuSlots
    {
        get { lock (SlotSync) return _gpuSlots; }
        set { lock (SlotSync) _gpuSlots = value; }
    }

    public static void NoteGpuVertexUse(long capacity, long used, int residentChunks)
    {
        Interlocked.Exchange(ref _gpuVertexCapacity, capacity);
        Interlocked.Exchange(ref _gpuVertexUsed, used);
        Volatile.Write(ref _gpuResidentChunks, residentChunks);
    }
    public static long GpuRefusalEvents => Interlocked.Read(ref _gpuRefusalEvents);
    public static long GpuRefusedBytes => Interlocked.Read(ref _gpuRefusedBytes);

    public static int MaxLoadsInFlight => Pressure switch
    {
        MemoryPressure.Normal => Volatile.Read(ref _normalLoadsInFlight),
        MemoryPressure.High => Math.Min(4, Volatile.Read(ref _normalLoadsInFlight)),
        _ => 2
    };

    public static int RetentionBufferChunks =>
        Pressure == MemoryPressure.Normal && ViewRadiusCap == int.MaxValue ? 1 : 0;

    /// <summary>View radius in chunks that fits in GPU memory; int.MaxValue while everything fits.</summary>
    public static int GpuRadiusCap => GpuViewCap.Radius;

    /// <summary>View radius in chunks that streaming fits in the RAM setting.</summary>
    public static int MemoryRadiusCap
    {
        get => Volatile.Read(ref _memoryRadiusCap);
        set => Volatile.Write(ref _memoryRadiusCap, value);
    }

    public static int ViewRadiusCap => Math.Min(GpuRadiusCap, MemoryRadiusCap);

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
        Math.Max(minimumChunks, Math.Min(radiusChunks, ViewRadiusCap));

    /// <summary>The PC's free memory right now (for volume generation); no limit if unknown.</summary>
    public static long FreePhysicalBytes()
    {
        MemoryStatusEx memory = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref memory)
            ? (long)Math.Min(memory.AvailablePhysical, (ulong)long.MaxValue)
            : long.MaxValue;
    }

    /// <summary>
    /// Atomically reserves temporary GPU memory against the current limit. The caller
    /// must release the reservation with AddGpu(-bytes) if ownership is not committed.
    /// </summary>
    public static bool TryReserveGpu(long bytes)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        while (true)
        {
            long current = Interlocked.Read(ref _gpuBytes);
            long limit = GpuLimitBytes;
            if (bytes > limit || current > limit - bytes) return false;
            if (Interlocked.CompareExchange(ref _gpuBytes, current + bytes, current) == current)
                return true;
        }
    }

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

    /// <summary>The pressure level (on a worker thread) or the RAM setting changed.</summary>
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
            long free = FreePhysicalBytes();
            if (free != long.MaxValue) Interlocked.Exchange(ref _availablePhysicalBytes, free);

            MemoryPressure next = Classify();
            MemoryPressure previous = (MemoryPressure)Interlocked.Exchange(ref _pressure, (int)next);
            // Recovery must be noticed even when nothing moves or loads any more.
            if (next != MemoryPressure.Normal)
            {
                _recoveryTimer ??= new System.Threading.Timer(static _ => Sample());
                _recoveryTimer.Change(SampleIntervalMilliseconds + 20, Timeout.Infinite);
            }
            if (next != previous) Changed?.Invoke();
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

    // Only the PC's free memory and the driver count here. The process size is no measure:
    // unloading chunks cannot lower it, and integrated GPUs put driver memory in it too.
    private static MemoryPressure Classify()
    {
        long available = AvailablePhysicalBytes;
        int gpuRefusals = Interlocked.Exchange(ref _gpuRefusals, 0);
        int gpuRefusalStreak = gpuRefusals > 0
            ? Interlocked.Increment(ref _gpuRefusalStreak)
            : Interlocked.Exchange(ref _gpuRefusalStreak, 0);
        if ((available > 0 && available < CriticalAvailableBytes) || gpuRefusalStreak >= 2)
            return MemoryPressure.Critical;
        // A single transient allocation refusal is a warning.
        if (gpuRefusals > 0 || (available > 0 && available < HighAvailableBytes))
            return MemoryPressure.High;
        if (Pressure != MemoryPressure.Normal && available > 0 && available < ResumeAvailableBytes)
            return MemoryPressure.High;
        return MemoryPressure.Normal;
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
