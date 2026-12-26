using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace VoxelForge.Native;

internal readonly record struct CpuHardwareProfile(
    string ProcessorName,
    string ProcessorVendor,
    string ProcessArchitecture,
    string OperatingSystemArchitecture,
    int LogicalProcessorCount,
    long TotalPhysicalMemoryBytes,
    long RuntimeMemoryBudgetBytes,
    int RecommendedMeshWorkers,
    string SimdSummary)
{
    public int MaximumSafeMeshWorkers
    {
        get
        {
            int cpuLimit = Math.Clamp(LogicalProcessorCount - 2, 1, 8);
            long memory = TotalPhysicalMemoryBytes > 0 ? TotalPhysicalMemoryBytes : RuntimeMemoryBudgetBytes;
            if (memory > 0 && memory < 8L * 1024 * 1024 * 1024)
                cpuLimit = Math.Min(cpuLimit, CpuWorkerScheduler.MinimumWorkers(LogicalProcessorCount));
            else if (memory > 0 && memory < 12L * 1024 * 1024 * 1024) cpuLimit = Math.Min(cpuLimit, 2);
            return cpuLimit;
        }
    }

    public static CpuHardwareProfile Detect()
    {
        int logicalProcessors = Math.Max(1, Environment.ProcessorCount);
        string processorName = ReadProcessorValue("ProcessorNameString", $"{RuntimeInformation.ProcessArchitecture} processor");
        string processorVendor = ReadProcessorValue("VendorIdentifier", "Unknown CPU vendor");
        string processArchitecture = RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            System.Runtime.InteropServices.Architecture.Arm64 => "ARM64",
            System.Runtime.InteropServices.Architecture.Arm => "ARM",
            _ => RuntimeInformation.ProcessArchitecture.ToString()
        };
        string operatingSystemArchitecture = RuntimeInformation.OSArchitecture.ToString();
        long physicalMemory = ReadTotalPhysicalMemory();

        long memoryBudget = 0;
        try { memoryBudget = Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes); }
        catch { }

        int meshWorkers = logicalProcessors switch
        {
            <= 4 => 1,
            <= 8 => 2,
            <= 12 => 3,
            _ => 4
        };
        long effectiveMemory = physicalMemory > 0 ? physicalMemory : memoryBudget;
        if (effectiveMemory > 0 && effectiveMemory < 8L * 1024 * 1024 * 1024)
            meshWorkers = 1;
        else if (effectiveMemory > 0 && effectiveMemory < 12L * 1024 * 1024 * 1024)
            meshWorkers = Math.Min(meshWorkers, 2);

        var simd = new List<string>(5);
        if (System.Numerics.Vector.IsHardwareAccelerated) simd.Add(".NET vectors");
        if (System.Runtime.Intrinsics.X86.Sse2.IsSupported) simd.Add("SSE2");
        if (System.Runtime.Intrinsics.X86.Avx.IsSupported) simd.Add("AVX");
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) simd.Add("AVX2");
        if (System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported) simd.Add("ARM SIMD");
        string simdSummary = simd.Count == 0 ? "baseline instructions" : string.Join(", ", simd.Distinct());

        return new(processorName, processorVendor, processArchitecture, operatingSystemArchitecture,
            logicalProcessors, physicalMemory, memoryBudget, meshWorkers, simdSummary);
    }

    public string ToDisplayString()
    {
        string ram = TotalPhysicalMemoryBytes > 0
            ? $"{TotalPhysicalMemoryBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB RAM"
            : "physical RAM unavailable";
        string memory = RuntimeMemoryBudgetBytes > 0
            ? $"{RuntimeMemoryBudgetBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB runtime budget"
            : "runtime memory budget unavailable";
        return $"CPU: {ProcessorName} ({ProcessorVendor}) · process {ProcessArchitecture} / OS {OperatingSystemArchitecture} · {LogicalProcessorCount} logical processors · {ram} · mesh workers {RecommendedMeshWorkers} start / {MaximumSafeMeshWorkers} max · {SimdSummary}. No AVX/AVX2 requirement.";
    }

    private static string ReadProcessorValue(string valueName, string fallback)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", writable: false);
            string? value = key?.GetValue(valueName) as string;
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        catch { }
        return fallback;
    }

    public static long TryReadVideoMemoryBytes(string gpuName)
    {
        try
        {
            using RegistryKey? adapters = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (adapters is null) return 0;
            foreach (string name in adapters.GetSubKeyNames())
            {
                if (name.Length != 4) continue;
                try
                {
                    using RegistryKey? adapter = adapters.OpenSubKey(name);
                    if (adapter?.GetValue("DriverDesc") is string description &&
                        gpuName.Contains(description, StringComparison.OrdinalIgnoreCase) &&
                        adapter.GetValue("HardwareInformation.qwMemorySize") is long bytes)
                        return bytes;
                }
                catch { }
            }
        }
        catch { }
        return 0;
    }

    private static long ReadTotalPhysicalMemory()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            return GlobalMemoryStatusEx(ref status) ? checked((long)status.TotalPhysicalMemory) : 0;
        }
        catch { return 0; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
