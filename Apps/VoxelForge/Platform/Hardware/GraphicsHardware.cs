using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace VoxelForge.Native;

internal readonly record struct ResourceBudgetProfile(
    int UsePercent, int MaxMeshWorkers, int MaxLoadsInFlight,
    int MaxChunkUploadsPerFrame, long MaxChunkUploadBytesPerFrame, long GpuLimitBytes);

internal readonly record struct GraphicsAdapterProfile(string Name, long DedicatedMemoryBytes);

internal readonly record struct CpuHardwareProfile(
    string ProcessorName, string ProcessorVendor, string ProcessArchitecture,
    string OperatingSystemArchitecture, int LogicalProcessorCount,
    long TotalPhysicalMemoryBytes, long RuntimeMemoryBudgetBytes,
    int RecommendedMeshWorkers, string SimdSummary,
    int GraphicsAdapterCount, long MaximumDedicatedGpuMemoryBytes, string GraphicsAdapterSummary)
{
    private const long Mb = 1024L * 1024L;
    private const long Gb = 1024L * Mb;

    public int MaximumSafeMeshWorkers
    {
        get
        {
            int cpuLimit = Math.Clamp(LogicalProcessorCount - 2, 1, 4);
            long memory = TotalPhysicalMemoryBytes > 0 ? TotalPhysicalMemoryBytes : RuntimeMemoryBudgetBytes;
            if (memory > 0 && memory < 8L * Gb) cpuLimit = 1;
            else if (memory > 0 && memory < 12L * Gb) cpuLimit = Math.Min(cpuLimit, 2);
            return cpuLimit;
        }
    }

    public int RecommendedResourceUsePercent
    {
        get
        {
            long ram = TotalPhysicalMemoryBytes > 0 ? TotalPhysicalMemoryBytes : RuntimeMemoryBudgetBytes;
            if (LogicalProcessorCount <= 4 || (ram > 0 && ram < 8L * Gb)) return 10;
            if (LogicalProcessorCount >= 12 && ram >= 24L * Gb &&
                (MaximumDedicatedGpuMemoryBytes >= 4L * Gb || GraphicsAdapterCount >= 2)) return 50;
            return 30;
        }
    }

    public ResourceBudgetProfile CreateResourceBudget(int usePercent)
    {
        int percent = usePercent is 10 or 30 or 50 ? usePercent : RecommendedResourceUsePercent;
        int workers = Math.Clamp((int)Math.Floor(LogicalProcessorCount * percent / 100.0),
            1, MaximumSafeMeshWorkers);
        long gpuMemorySource = MaximumDedicatedGpuMemoryBytes > 0
            ? MaximumDedicatedGpuMemoryBytes
            : Math.Max(TotalPhysicalMemoryBytes, RuntimeMemoryBudgetBytes);
        double gpuShare = MaximumDedicatedGpuMemoryBytes > 0 ? 0.15 : 0.05;
        long gpuLimit = Math.Clamp((long)(gpuMemorySource * percent / 100.0 * gpuShare),
            128L * Mb, 384L * Mb);
        int loadSlots = percent switch { 10 => 1, 30 => 2, _ => 3 };
        int uploads = percent switch { 10 => 1, 30 => 2, _ => 3 };
        long uploadBytes = percent switch { 10 => 4L * Mb, 30 => 8L * Mb, _ => 12L * Mb };
        return new ResourceBudgetProfile(percent, workers, loadSlots, uploads, uploadBytes, gpuLimit);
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
        try { memoryBudget = Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes); } catch { }

        int meshWorkers = logicalProcessors switch { <= 4 => 1, <= 8 => 2, <= 12 => 3, _ => 4 };
        long effectiveMemory = physicalMemory > 0 ? physicalMemory : memoryBudget;
        if (effectiveMemory > 0 && effectiveMemory < 8L * Gb) meshWorkers = 1;
        else if (effectiveMemory > 0 && effectiveMemory < 12L * Gb) meshWorkers = Math.Min(meshWorkers, 2);

        var simd = new List<string>(5);
        if (System.Numerics.Vector.IsHardwareAccelerated) simd.Add(".NET vectors");
        if (System.Runtime.Intrinsics.X86.Sse2.IsSupported) simd.Add("SSE2");
        if (System.Runtime.Intrinsics.X86.Avx.IsSupported) simd.Add("AVX");
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) simd.Add("AVX2");
        if (System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported) simd.Add("ARM SIMD");
        string simdSummary = simd.Count == 0 ? "baseline instructions" : string.Join(", ", simd.Distinct());

        GraphicsAdapterProfile[] adapters = DetectGraphicsAdapters();
        long maximumGpuMemory = adapters.Length == 0 ? 0 : adapters.Max(a => a.DedicatedMemoryBytes);
        string adapterSummary = adapters.Length == 0
            ? "GPU adapters unavailable"
            : string.Join(" · ", adapters.Select(a => a.DedicatedMemoryBytes > 0
                ? $"{a.Name} ({a.DedicatedMemoryBytes / (double)Gb:0.0} GB)"
                : a.Name));
        return new CpuHardwareProfile(processorName, processorVendor, processArchitecture,
            operatingSystemArchitecture, logicalProcessors, physicalMemory, memoryBudget,
            meshWorkers, simdSummary, adapters.Length, maximumGpuMemory, adapterSummary);
    }

    public string ToDisplayString()
    {
        string ram = TotalPhysicalMemoryBytes > 0
            ? $"{TotalPhysicalMemoryBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB RAM"
            : "physical RAM unavailable";
        return $"CPU: {ProcessorName} · {LogicalProcessorCount} logical processors · {ram} · GPU: {GraphicsAdapterCount} adapter(s) · {GraphicsAdapterSummary}.";
    }

    private static GraphicsAdapterProfile[] DetectGraphicsAdapters()
    {
        var adapters = new List<GraphicsAdapterProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (uint index = 0; index < 16; index++)
            {
                var device = new NativeDisplayDevice
                {
                    Size = Marshal.SizeOf<NativeDisplayDevice>(),
                    DeviceName = string.Empty, DeviceString = string.Empty,
                    DeviceId = string.Empty, DeviceKey = string.Empty
                };
                if (!EnumDisplayDevices(null, index, ref device, 0)) break;
                if ((device.StateFlags & DisplayDeviceAttachedToDesktop) == 0) continue;
                string identity = string.IsNullOrWhiteSpace(device.DeviceId) ? device.DeviceName : device.DeviceId;
                if (!seen.Add(identity)) continue;
                string name = string.IsNullOrWhiteSpace(device.DeviceString) ? device.DeviceName : device.DeviceString.Trim();
                adapters.Add(new GraphicsAdapterProfile(name, ReadDedicatedMemory(device.DeviceKey)));
            }
        }
        catch { }
        return adapters.ToArray();
    }

    private static long ReadDedicatedMemory(string? deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) return 0;
        try
        {
            const string machinePrefix = @"\Registry\Machine\";
            string path = deviceKey.StartsWith(machinePrefix, StringComparison.OrdinalIgnoreCase)
                ? deviceKey[machinePrefix.Length..]
                : deviceKey.TrimStart('\\');
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(path, writable: false);
            if (key is null) return 0;
            foreach (string name in new[] { "HardwareInformation.qwMemorySize", "HardwareInformation.MemorySize" })
            {
                object? value = key.GetValue(name);
                long bytes = value switch
                {
                    byte[] data when data.Length >= 8 => ToPositiveLong(BitConverter.ToUInt64(data, 0)),
                    byte[] data when data.Length >= 4 => BitConverter.ToUInt32(data, 0),
                    long number => Math.Max(0, number),
                    int number => Math.Max(0, number),
                    uint number => number,
                    ulong number => ToPositiveLong(number),
                    _ => 0
                };
                if (bytes > 0) return bytes;
            }
        }
        catch { }
        return 0;
    }

    private static long ToPositiveLong(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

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

    private static long ReadTotalPhysicalMemory()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            return GlobalMemoryStatusEx(ref status) ? checked((long)status.TotalPhysicalMemory) : 0;
        }
        catch { return 0; }
    }

    private const int DisplayDeviceAttachedToDesktop = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeDisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? deviceName, uint deviceNumber,
        ref NativeDisplayDevice displayDevice, uint flags);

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
