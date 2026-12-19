using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VoxelForge.Native;

internal sealed record SystemResourceSnapshot(
    DateTime TimestampUtc,
    double SystemCpuPercent,
    double ProcessCpuPercentOfMachine,
    double ProcessCpuCorePercent,
    ulong TotalPhysicalBytes,
    ulong AvailablePhysicalBytes,
    uint SystemMemoryLoadPercent,
    ulong TotalPageFileBytes,
    ulong AvailablePageFileBytes,
    long ProcessWorkingSetBytes,
    long ProcessPrivateBytes,
    long ProcessVirtualBytes,
    long ProcessPeakWorkingSetBytes,
    long ManagedHeapBytes,
    long ManagedCommittedBytes,
    long ManagedFragmentedBytes,
    long ProcessAllocatedBytesPerSecond,
    double ProcessReadBytesPerSecond,
    double ProcessWriteBytesPerSecond,
    double ProcessReadOperationsPerSecond,
    double ProcessWriteOperationsPerSecond,
    double ProcessOtherOperationsPerSecond,
    int ProcessThreadCount,
    int ProcessHandleCount,
    int ThreadPoolThreadCount,
    long ThreadPoolPendingWorkItems,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    double SystemGpuPeakEnginePercent,
    string SystemGpuPeakEngine,
    IReadOnlyDictionary<string, double> SystemGpuEngines,
    ulong SystemDedicatedGpuBytes,
    ulong SystemDedicatedGpuLimitBytes,
    ulong SystemSharedGpuBytes,
    double ProcessGpuPeakEnginePercent,
    string ProcessGpuPeakEngine,
    IReadOnlyDictionary<string, double> ProcessGpuEngines,
    ulong ProcessDedicatedGpuBytes,
    ulong ProcessSharedGpuBytes,
    string GpuCounterStatus);

/// <summary>
/// Samples operating-system and process resource counters once per second during
/// an explicit in-game benchmark. It does not enumerate adapters or hardware.
/// </summary>
internal sealed class SystemResourceMonitor : IDisposable
{
    private readonly Process _process;
    private readonly object _sampleLock = new();
    private System.Threading.Timer? _timer;
    private WindowsGpuCounterReader? _gpuReader;
    private SystemResourceSnapshot? _latest;
    private int _gpuEnabled;
    private int _sampling;
    private volatile bool _disposed;
    private long _lastSampleTimestamp;
    private double _lastProcessCpuSeconds;
    private ulong _lastSystemIdle;
    private ulong _lastSystemKernel;
    private ulong _lastSystemUser;
    private ulong _lastReadBytes;
    private ulong _lastWriteBytes;
    private ulong _lastReadOperations;
    private ulong _lastWriteOperations;
    private ulong _lastOtherOperations;
    private long _lastAllocatedBytes;

    public SystemResourceMonitor(bool gpuEnabled)
    {
        _process = Process.GetCurrentProcess();
        _gpuEnabled = gpuEnabled ? 1 : 0;
        CaptureBaselines();
    }

    public SystemResourceSnapshot? Latest => Volatile.Read(ref _latest);

    public void Start()
    {
        if (_disposed || _timer is not null) return;
        _timer = new System.Threading.Timer(Sample, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    public void SetGpuEnabled(bool enabled) => Volatile.Write(ref _gpuEnabled, enabled ? 1 : 0);

    private void CaptureBaselines()
    {
        _lastSampleTimestamp = Stopwatch.GetTimestamp();
        try { _lastProcessCpuSeconds = _process.TotalProcessorTime.TotalSeconds; } catch { }
        TryGetSystemTimes(out _lastSystemIdle, out _lastSystemKernel, out _lastSystemUser);
        try
        {
            if (GetProcessIoCounters(_process.Handle, out IoCounters io))
            {
                _lastReadBytes = io.ReadTransferCount;
                _lastWriteBytes = io.WriteTransferCount;
                _lastReadOperations = io.ReadOperationCount;
                _lastWriteOperations = io.WriteOperationCount;
                _lastOtherOperations = io.OtherOperationCount;
            }
        }
        catch { }
        _lastAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
    }

    private void Sample(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try
        {
            lock (_sampleLock)
            {
                if (_disposed) return;
                long now = Stopwatch.GetTimestamp();
                double elapsed = Math.Max(0.001, (now - _lastSampleTimestamp) / (double)Stopwatch.Frequency);
                _lastSampleTimestamp = now;

                double processCpuSeconds = _lastProcessCpuSeconds;
                long workingSet = 0, privateBytes = 0, virtualBytes = 0, peakWorkingSet = 0;
                int threadCount = 0, handleCount = 0;
                try
                {
                    _process.Refresh();
                    processCpuSeconds = _process.TotalProcessorTime.TotalSeconds;
                    workingSet = _process.WorkingSet64;
                    privateBytes = _process.PrivateMemorySize64;
                    virtualBytes = _process.VirtualMemorySize64;
                    peakWorkingSet = _process.PeakWorkingSet64;
                    threadCount = _process.Threads.Count;
                    handleCount = _process.HandleCount;
                }
                catch { }

                double processCpuDelta = Math.Max(0, processCpuSeconds - _lastProcessCpuSeconds);
                _lastProcessCpuSeconds = processCpuSeconds;
                double processCorePercent = processCpuDelta / elapsed * 100.0;
                double processMachinePercent = processCorePercent / Math.Max(1, Environment.ProcessorCount);

                double systemCpuPercent = 0;
                if (TryGetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
                {
                    ulong idleDelta = idle >= _lastSystemIdle ? idle - _lastSystemIdle : 0;
                    ulong kernelDelta = kernel >= _lastSystemKernel ? kernel - _lastSystemKernel : 0;
                    ulong userDelta = user >= _lastSystemUser ? user - _lastSystemUser : 0;
                    ulong totalDelta = kernelDelta + userDelta;
                    if (totalDelta > 0)
                        systemCpuPercent = Math.Clamp(100.0 * (totalDelta - Math.Min(totalDelta, idleDelta)) / totalDelta, 0, 100);
                    _lastSystemIdle = idle;
                    _lastSystemKernel = kernel;
                    _lastSystemUser = user;
                }

                double readBytesPerSecond = 0, writeBytesPerSecond = 0;
                double readOperationsPerSecond = 0, writeOperationsPerSecond = 0, otherOperationsPerSecond = 0;
                try
                {
                    if (GetProcessIoCounters(_process.Handle, out IoCounters io))
                    {
                        ulong readDelta = io.ReadTransferCount >= _lastReadBytes ? io.ReadTransferCount - _lastReadBytes : 0;
                        ulong writeDelta = io.WriteTransferCount >= _lastWriteBytes ? io.WriteTransferCount - _lastWriteBytes : 0;
                        ulong readOperationsDelta = io.ReadOperationCount >= _lastReadOperations ? io.ReadOperationCount - _lastReadOperations : 0;
                        ulong writeOperationsDelta = io.WriteOperationCount >= _lastWriteOperations ? io.WriteOperationCount - _lastWriteOperations : 0;
                        ulong otherOperationsDelta = io.OtherOperationCount >= _lastOtherOperations ? io.OtherOperationCount - _lastOtherOperations : 0;
                        readBytesPerSecond = readDelta / elapsed;
                        writeBytesPerSecond = writeDelta / elapsed;
                        readOperationsPerSecond = readOperationsDelta / elapsed;
                        writeOperationsPerSecond = writeOperationsDelta / elapsed;
                        otherOperationsPerSecond = otherOperationsDelta / elapsed;
                        _lastReadBytes = io.ReadTransferCount;
                        _lastWriteBytes = io.WriteTransferCount;
                        _lastReadOperations = io.ReadOperationCount;
                        _lastWriteOperations = io.WriteOperationCount;
                        _lastOtherOperations = io.OtherOperationCount;
                    }
                }
                catch { }

                long allocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
                long allocatedPerSecond = (long)(Math.Max(0, allocatedBytes - _lastAllocatedBytes) / elapsed);
                _lastAllocatedBytes = allocatedBytes;

                var memory = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                bool memoryAvailable = GlobalMemoryStatusEx(ref memory);
                GCMemoryInfo gcMemory = GC.GetGCMemoryInfo();

                double systemGpuPeak = 0, processGpuPeak = 0;
                string systemGpuEngine = "Unavailable", processGpuEngine = "Unavailable";
                IReadOnlyDictionary<string, double> systemGpuEngines = new Dictionary<string, double>();
                IReadOnlyDictionary<string, double> processGpuEngines = new Dictionary<string, double>();
                ulong systemDedicatedGpuBytes = 0, systemDedicatedGpuLimitBytes = 0, systemSharedGpuBytes = 0;
                ulong dedicatedGpuBytes = 0, sharedGpuBytes = 0;
                string gpuStatus = "GPU counters disabled";
                if (Volatile.Read(ref _gpuEnabled) != 0)
                {
                    _gpuReader ??= new WindowsGpuCounterReader();
                    GpuCounterSnapshot gpu = _gpuReader.Sample(Environment.ProcessId);
                    systemGpuPeak = gpu.SystemPeakPercent;
                    processGpuPeak = gpu.ProcessPeakPercent;
                    systemGpuEngine = gpu.SystemPeakEngine;
                    systemGpuEngines = gpu.SystemEngines;
                    systemDedicatedGpuBytes = gpu.SystemDedicatedBytes;
                    systemDedicatedGpuLimitBytes = gpu.SystemDedicatedLimitBytes;
                    systemSharedGpuBytes = gpu.SystemSharedBytes;
                    processGpuEngine = gpu.ProcessPeakEngine;
                    processGpuEngines = gpu.ProcessEngines;
                    dedicatedGpuBytes = gpu.ProcessDedicatedBytes;
                    sharedGpuBytes = gpu.ProcessSharedBytes;
                    gpuStatus = gpu.Status;
                }

                ulong totalPhysical = memoryAvailable ? memory.TotalPhysicalMemory : 0;
                ulong availablePhysical = memoryAvailable ? memory.AvailablePhysicalMemory : 0;
                ulong totalPageFile = memoryAvailable ? memory.TotalPageFile : 0;
                ulong availablePageFile = memoryAvailable ? memory.AvailablePageFile : 0;
                var snapshot = new SystemResourceSnapshot(
                    DateTime.UtcNow,
                    systemCpuPercent,
                    processMachinePercent,
                    processCorePercent,
                    totalPhysical,
                    availablePhysical,
                    memoryAvailable ? memory.MemoryLoad : 0,
                    totalPageFile,
                    availablePageFile,
                    workingSet,
                    privateBytes,
                    virtualBytes,
                    peakWorkingSet,
                    GC.GetTotalMemory(false),
                    gcMemory.TotalCommittedBytes,
                    gcMemory.FragmentedBytes,
                    allocatedPerSecond,
                    readBytesPerSecond,
                    writeBytesPerSecond,
                    readOperationsPerSecond,
                    writeOperationsPerSecond,
                    otherOperationsPerSecond,
                    threadCount,
                    handleCount,
                    ThreadPool.ThreadCount,
                    ThreadPool.PendingWorkItemCount,
                    GC.CollectionCount(0),
                    GC.CollectionCount(1),
                    GC.CollectionCount(2),
                    systemGpuPeak,
                    systemGpuEngine,
                    systemGpuEngines,
                    systemDedicatedGpuBytes,
                    systemDedicatedGpuLimitBytes,
                    systemSharedGpuBytes,
                    processGpuPeak,
                    processGpuEngine,
                    processGpuEngines,
                    dedicatedGpuBytes,
                    sharedGpuBytes,
                    gpuStatus);
                Volatile.Write(ref _latest, snapshot);
            }
        }
        catch
        {
            // Diagnostics must never affect editing, rendering, or audio.
        }
        finally
        {
            Volatile.Write(ref _sampling, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        _timer = null;
        lock (_sampleLock)
        {
            _gpuReader?.Dispose();
            _gpuReader = null;
            _process.Dispose();
        }
    }

    private static bool TryGetSystemTimes(out ulong idle, out ulong kernel, out ulong user)
    {
        idle = kernel = user = 0;
        if (!GetSystemTimes(out NativeFileTime idleTime, out NativeFileTime kernelTime, out NativeFileTime userTime))
            return false;
        idle = idleTime.Value;
        kernel = kernelTime.Value;
        user = userTime.Value;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysicalMemory;
        public ulong AvailablePhysicalMemory;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out NativeFileTime idleTime, out NativeFileTime kernelTime, out NativeFileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr processHandle, out IoCounters ioCounters);

    private readonly record struct GpuCounterSnapshot(
        double SystemPeakPercent,
        string SystemPeakEngine,
        IReadOnlyDictionary<string, double> SystemEngines,
        ulong SystemDedicatedBytes,
        ulong SystemDedicatedLimitBytes,
        ulong SystemSharedBytes,
        double ProcessPeakPercent,
        string ProcessPeakEngine,
        IReadOnlyDictionary<string, double> ProcessEngines,
        ulong ProcessDedicatedBytes,
        ulong ProcessSharedBytes,
        string Status);

    /// <summary>Persistent PDH counters; samples GPU engine activity without adapter enumeration.</summary>
    private sealed class WindowsGpuCounterReader : IDisposable
    {
        private const uint PdhMoreData = 0x800007D2;
        private const uint FormatDouble = 0x00000200;
        private const uint ValidData = 0;
        private const uint NewData = 1;
        private IntPtr _query;
        private IntPtr _engineCounter;
        private IntPtr _adapterDedicatedCounter;
        private IntPtr _adapterDedicatedLimitCounter;
        private IntPtr _adapterSharedCounter;
        private IntPtr _processDedicatedCounter;
        private IntPtr _processSharedCounter;
        private string _status = "GPU performance counters not available";
        private bool _initialized;

        public GpuCounterSnapshot Sample(int processId)
        {
            EnsureInitialized();
            if (_query == IntPtr.Zero || _engineCounter == IntPtr.Zero)
                return Empty(_status);

            uint collectStatus = PdhCollectQueryData(_query);
            if (collectStatus != 0)
                return Empty($"PDH sample error 0x{collectStatus:X8}");

            string processToken = $"pid_{processId}_";
            var systemByEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var processByEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            double systemPeak = 0, processPeak = 0;
            string systemPeakEngine = "Unknown", processPeakEngine = "Unknown";

            foreach (var item in ReadCounter(_engineCounter))
            {
                double value = Math.Clamp(item.Value, 0, 100);
                string engine = ParseEngineType(item.Name);
                if (!systemByEngine.TryGetValue(engine, out double systemCurrent) || value > systemCurrent)
                    systemByEngine[engine] = value;
                if (value > systemPeak) { systemPeak = value; systemPeakEngine = engine; }

                if (item.Name.Contains(processToken, StringComparison.OrdinalIgnoreCase))
                {
                    if (!processByEngine.TryGetValue(engine, out double processCurrent) || value > processCurrent)
                        processByEngine[engine] = value;
                    if (value > processPeak) { processPeak = value; processPeakEngine = engine; }
                }
            }

            ulong systemDedicated = SumCounter(_adapterDedicatedCounter, null);
            ulong systemDedicatedLimit = SumCounter(_adapterDedicatedLimitCounter, null);
            ulong systemShared = SumCounter(_adapterSharedCounter, null);
            ulong dedicated = SumCounter(_processDedicatedCounter, processToken);
            ulong shared = SumCounter(_processSharedCounter, processToken);
            string status = _status;
            if (systemByEngine.Count == 0) status = "GPU engine counters returned no samples";
            else status = "Windows GPU Engine counters · busiest engine per type; values are driver-reported estimates";

            return new GpuCounterSnapshot(systemPeak, systemPeakEngine, systemByEngine, systemDedicated,
                systemDedicatedLimit, systemShared, processPeak, processPeakEngine, processByEngine, dedicated, shared, status);
        }

        private void EnsureInitialized()
        {
            if (_initialized) return;
            _initialized = true;
            uint status = PdhOpenQuery(IntPtr.Zero, UIntPtr.Zero, out _query);
            if (status != 0) { _query = IntPtr.Zero; _status = $"PDH open error 0x{status:X8}"; return; }

            _engineCounter = AddCounter(@"\GPU Engine(*)\Utilization Percentage");
            _adapterDedicatedCounter = AddCounter(@"\GPU Adapter Memory(*)\Dedicated Usage");
            _adapterDedicatedLimitCounter = AddCounter(@"\GPU Adapter Memory(*)\Dedicated Limit");
            _adapterSharedCounter = AddCounter(@"\GPU Adapter Memory(*)\Shared Usage");
            _processDedicatedCounter = AddCounter(@"\GPU Process Memory(*)\Dedicated Usage");
            _processSharedCounter = AddCounter(@"\GPU Process Memory(*)\Shared Usage");
            if (_engineCounter == IntPtr.Zero)
            {
                _status = "Windows GPU Engine counters are unavailable on this driver";
                return;
            }
            uint collect = PdhCollectQueryData(_query);
            _status = collect == 0 ? "GPU counters initialized; waiting for next interval" : $"PDH initial sample error 0x{collect:X8}";
        }

        private IntPtr AddCounter(string path)
        {
            uint status = PdhAddEnglishCounter(_query, path, IntPtr.Zero, out IntPtr counter);
            return status == 0 ? counter : IntPtr.Zero;
        }

        private static List<(string Name, double Value)> ReadCounter(IntPtr counter)
        {
            var result = new List<(string Name, double Value)>();
            if (counter == IntPtr.Zero) return result;
            uint size = 0, count = 0;
            uint status = PdhGetFormattedCounterArray(counter, FormatDouble, ref size, ref count, IntPtr.Zero);
            if (status != PdhMoreData || size == 0 || count == 0) return result;

            IntPtr buffer = Marshal.AllocHGlobal(checked((int)size));
            try
            {
                status = PdhGetFormattedCounterArray(counter, FormatDouble, ref size, ref count, buffer);
                if (status != 0) return result;
                int stride = Marshal.SizeOf<PdhFormattedCounterItem>();
                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPointer = IntPtr.Add(buffer, checked(i * stride));
                    PdhFormattedCounterItem item = Marshal.PtrToStructure<PdhFormattedCounterItem>(itemPointer);
                    if (item.Name == IntPtr.Zero || (item.Value.CStatus != ValidData && item.Value.CStatus != NewData)) continue;
                    string? name = Marshal.PtrToStringUni(item.Name);
                    if (!string.IsNullOrEmpty(name) && double.IsFinite(item.Value.DoubleValue))
                        result.Add((name, item.Value.DoubleValue));
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return result;
        }

        private ulong SumCounter(IntPtr counter, string? processToken)
        {
            ulong total = 0;
            foreach (var item in ReadCounter(counter))
            {
                if (processToken is not null && !item.Name.Contains(processToken, StringComparison.OrdinalIgnoreCase)) continue;
                if (item.Value <= 0) continue;
                double value = Math.Min(item.Value, (double)ulong.MaxValue);
                ulong bytes = value >= (double)ulong.MaxValue ? ulong.MaxValue : (ulong)value;
                total = total > ulong.MaxValue - bytes ? ulong.MaxValue : total + bytes;
            }
            return total;
        }

        private static string ParseEngineType(string instanceName)
        {
            const string marker = "engtype_";
            int start = instanceName.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return "Other";
            start += marker.Length;
            int end = instanceName.IndexOf('_', start);
            return end > start ? instanceName[start..end] : instanceName[start..];
        }

        private static GpuCounterSnapshot Empty(string status) =>
            new(0, "Unavailable", new Dictionary<string, double>(), 0, 0, 0,
                0, "Unavailable", new Dictionary<string, double>(), 0, 0, status);

        public void Dispose()
        {
            if (_query != IntPtr.Zero)
            {
                try { PdhCloseQuery(_query); } catch { }
                _query = IntPtr.Zero;
            }
            _engineCounter = _adapterDedicatedCounter = _adapterDedicatedLimitCounter = _adapterSharedCounter = IntPtr.Zero;
            _processDedicatedCounter = _processSharedCounter = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFormattedCounterValue
        {
            public uint CStatus;
            public uint Padding;
            public double DoubleValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFormattedCounterItem
        {
            public IntPtr Name;
            public PdhFormattedCounterValue Value;
        }

        [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint PdhOpenQuery(IntPtr dataSource, UIntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint PdhAddEnglishCounter(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData", ExactSpelling = true)]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

        [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery", ExactSpelling = true)]
        private static extern uint PdhCloseQuery(IntPtr query);
    }
}
