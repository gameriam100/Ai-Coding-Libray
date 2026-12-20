using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace VoxelForge.Native;

internal enum MemoryPressure { Normal, High, Critical }

internal static class MemoryBudget
{
    private const long Mb = 1024L * 1024L;
    public const long TotalLimitBytes = 1024L * Mb;
    private static long _gpuLimitBytes = 288L * Mb;
    private static int _maxMeshWorkers = 2;
    private static int _maxLoadsInFlight = 3;
    private static int _maxChunkUploadsPerFrame = 3;
    private static long _maxChunkUploadBytesPerFrame = 12L * Mb;
    private const long GpuBaselineBytes = 96L * Mb;
    private const long ChunkReserveBytes = 4L * Mb;
    private const long HighBytes = 860L * Mb;
    private const long CriticalBytes = 940L * Mb;
    private const long ResumeBytes = 780L * Mb;
    public const long ManagedHeapSoftLimitBytes = 448L * Mb;
    private const long ManagedHeapHighBytes = 384L * Mb;
    private const long ManagedHeapResumeBytes = 352L * Mb;
    private const long HighAvailableBytes = 192L * Mb;
    private const long CriticalAvailableBytes = 96L * Mb;
    private const long ResumeAvailableBytes = 256L * Mb;
    private const long SampleIntervalMilliseconds = 500;
    private const long CompactIntervalSeconds = 5;
    private const int CooldownSamples = 3;
    private const int RecoverSamples = 10;
    private const int MaxRadiusReduction = 29;

    public static long GpuLimitBytes => Interlocked.Read(ref _gpuLimitBytes);
    public static int MaxMeshWorkers => Volatile.Read(ref _maxMeshWorkers);
    public static int MaxChunkUploadsPerFrame => Volatile.Read(ref _maxChunkUploadsPerFrame);
    public static long MaxChunkUploadBytesPerFrame => Interlocked.Read(ref _maxChunkUploadBytesPerFrame);

    public static void Configure(ResourceBudgetProfile profile)
    {
        Interlocked.Exchange(ref _gpuLimitBytes, profile.GpuLimitBytes);
        Volatile.Write(ref _maxMeshWorkers, Math.Clamp(profile.MaxMeshWorkers, 1, 4));
        Volatile.Write(ref _maxLoadsInFlight, Math.Clamp(profile.MaxLoadsInFlight, 1, 3));
        Volatile.Write(ref _maxChunkUploadsPerFrame, Math.Clamp(profile.MaxChunkUploadsPerFrame, 1, 3));
        Interlocked.Exchange(ref _maxChunkUploadBytesPerFrame,
            Math.Clamp(profile.MaxChunkUploadBytesPerFrame, 4L * Mb, 12L * Mb));
    }

    private static readonly Process CurrentProcess = Process.GetCurrentProcess();
    private static long _gpuBytes = GpuBaselineBytes;
    private static long _processBytes;
    private static long _managedHeapBytes;
    private static long _availablePhysicalBytes;
    private static long _lastSampleTimestamp;
    private static long _lastCompactTimestamp;
    private static int _pressure;
    private static int _radiusReduction;
    private static int _cooldown;
    private static int _calmSamples;
    private static int _gpuRefusals;

    public static MemoryPressure Pressure => (MemoryPressure)Volatile.Read(ref _pressure);
    public static long GpuBytes => Interlocked.Read(ref _gpuBytes);
    public static long ProcessBytes => Interlocked.Read(ref _processBytes);
    public static long ManagedHeapBytes => Interlocked.Read(ref _managedHeapBytes);
    public static long AvailablePhysicalBytes => Interlocked.Read(ref _availablePhysicalBytes);
    public static long TotalBytes => ProcessBytes + GpuBytes;

    public static int MaxLoadsInFlight => Pressure switch
    {
        MemoryPressure.Normal => Volatile.Read(ref _maxLoadsInFlight),
        MemoryPressure.High => Math.Max(1, Volatile.Read(ref _maxLoadsInFlight) - 1),
        _ => 1
    };

    public static int RetentionBufferChunks => Pressure == MemoryPressure.Normal ? 1 : 0;

    public static float MaxRenderScale => Pressure == MemoryPressure.Critical ? 0.5f : 0.75f;

    public static int ClampSamples(int requestedSamples) => 0;

    public static int ClampRadius(int radiusChunks, int minimumChunks) =>
        Math.Max(minimumChunks, radiusChunks - Volatile.Read(ref _radiusReduction));

    public static bool CanAdmitChunk() =>
        Pressure == MemoryPressure.Normal &&
        GpuBytes + ChunkReserveBytes <= GpuLimitBytes &&
        TotalBytes + ChunkReserveBytes <= HighBytes &&
        ManagedHeapBytes < ManagedHeapHighBytes &&
        (AvailablePhysicalBytes == 0 || AvailablePhysicalBytes >= HighAvailableBytes);

    public static void AddGpu(long deltaBytes) => Interlocked.Add(ref _gpuBytes, deltaBytes);

    public static void NoteGpuRefusal() => Interlocked.Increment(ref _gpuRefusals);

    public static void Sample()
    {
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastSampleTimestamp);
        if (last != 0 && (now - last) * 1000 / Stopwatch.Frequency < SampleIntervalMilliseconds) return;
        Interlocked.Exchange(ref _lastSampleTimestamp, now);

        CurrentProcess.Refresh();
        Interlocked.Exchange(ref _processBytes, CurrentProcess.PrivateMemorySize64);
        Interlocked.Exchange(ref _managedHeapBytes, GC.GetTotalMemory(false));
        MemoryStatusEx memory = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref memory))
            Interlocked.Exchange(ref _availablePhysicalBytes, (long)Math.Min(memory.AvailablePhysical, (ulong)long.MaxValue));

        MemoryPressure next = Classify();
        Volatile.Write(ref _pressure, (int)next);
        AdjustRadius(next);
        if (next == MemoryPressure.Critical) Compact(now);
    }

    private static MemoryPressure Classify()
    {
        long total = TotalBytes;
        long gpu = GpuBytes;
        long available = AvailablePhysicalBytes;
        long managedHeap = ManagedHeapBytes;
        if (Interlocked.Exchange(ref _gpuRefusals, 0) > 0 ||
            managedHeap >= ManagedHeapSoftLimitBytes ||
            total >= CriticalBytes || total >= TotalLimitBytes || gpu >= GpuLimitBytes ||
            (available > 0 && available < CriticalAvailableBytes))
            return MemoryPressure.Critical;
        if (total >= HighBytes || gpu >= GpuLimitBytes * 9 / 10 || managedHeap >= ManagedHeapHighBytes ||
            (available > 0 && available < HighAvailableBytes))
            return MemoryPressure.High;
        if (Pressure != MemoryPressure.Normal &&
            (total > ResumeBytes || managedHeap > ManagedHeapResumeBytes ||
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
        if (pressure != MemoryPressure.Normal)
        {
            _calmSamples = 0;
            int step = pressure == MemoryPressure.Critical ? 2 : 1;
            int next = Math.Min(MaxRadiusReduction, reduction + step);
            if (next == reduction) return;
            Volatile.Write(ref _radiusReduction, next);
            _cooldown = CooldownSamples;
            return;
        }

        if (reduction == 0 || TotalBytes >= ResumeBytes || ManagedHeapBytes > ManagedHeapResumeBytes)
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

    private static void Compact(long now)
    {
        long last = Interlocked.Read(ref _lastCompactTimestamp);
        if (last != 0 && now - last < CompactIntervalSeconds * Stopwatch.Frequency) return;
        Interlocked.Exchange(ref _lastCompactTimestamp, now);
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
    }
}
