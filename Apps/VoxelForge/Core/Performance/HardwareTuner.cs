namespace VoxelForge.Native;

internal enum HardwareTier { Low, Mid, High }

/// <summary>Zero or empty means "unknown".</summary>
internal readonly record struct HardwareInfo(
    string GpuName,
    long VideoMemoryBytes,
    int LogicalCores,
    long PhysicalMemoryBytes,
    bool SoftwareRenderer = false);

internal readonly record struct HardwareTuning(
    HardwareTier Tier,
    int RenderDistanceChunks,
    float StaticRenderScale,
    float MotionScaleFloor,
    int AntiAliasingSamples,
    int MeshWorkers,
    int LoadsInFlight,
    double UploadMilliseconds,
    long GpuLimitBytes);

internal static class HardwareTuner
{
    public const int SettingsVersion = 5;

    /// <summary>"Low" was the old default nobody chose: before version 5 it becomes "Auto", once.</summary>
    public static string MigratePreset(string preset, int settingsVersion) =>
        settingsVersion < SettingsVersion && preset == "Low" ? "Auto" : preset;

    private const long Mb = 1024L * 1024L;
    private const long Gb = 1024L * Mb;

    public static HardwareTier Classify(in HardwareInfo info)
    {
        string gpu = (info.GpuName ?? "").ToUpperInvariant();
        bool intel = gpu.Contains("INTEL");
        // Only the A and B series cards (A380, B580) are discrete; "Arc Graphics" is built into the CPU,
        // and so are Panther Lake's B370 and B390.
        bool arcNamed = intel && gpu.Contains("ARC");
        bool arc = arcNamed && System.Text.RegularExpressions.Regex.IsMatch(gpu, @"\b(?!B3[79]0\b)[AB]\d{2,3}M?\b");
        // Plain "Intel(R) HD/UHD Graphics" is far weaker than Iris Xe.
        bool weakIntel = intel && !arcNamed && !gpu.Contains("IRIS") && gpu.Contains("HD GRAPHICS");
        // Integrated GPUs report a token amount of dedicated memory; ignore it there.
        bool discrete = arc || gpu.Contains("GEFORCE") || gpu.Contains("RTX") || gpu.Contains("GTX") ||
            gpu.Contains("QUADRO") || gpu.Contains("RADEON RX") || gpu.Contains("RADEON PRO");
        // Machines sold as "8 GB" report a little less.
        long ram = info.PhysicalMemoryBytes;

        if (info.SoftwareRenderer || weakIntel ||
            (info.LogicalCores > 0 && info.LogicalCores <= 4) ||
            (ram > 0 && ram < 7 * Gb) ||
            (discrete && info.VideoMemoryBytes > 0 && info.VideoMemoryBytes < 3 * Gb / 2))
            return HardwareTier.Low;

        if (discrete && info.LogicalCores >= 8 && ram >= 15 * Gb &&
            (info.VideoMemoryBytes == 0 || info.VideoMemoryBytes >= 7 * Gb / 2))
            return HardwareTier.High;

        return HardwareTier.Mid;
    }

    public static HardwareTuning Tune(in HardwareInfo info)
    {
        HardwareTier tier = Classify(info);
        int spareCores = Math.Max(1, info.LogicalCores - 2);
        int workers = Math.Min(spareCores, tier switch { HardwareTier.Low => 2, HardwareTier.Mid => 4, _ => 8 });
        if (info.PhysicalMemoryBytes > 0 && info.PhysicalMemoryBytes < 7 * Gb) workers = 1;
        return tier switch
        {
            HardwareTier.Low => new(tier, 6, 0.75f, 0.35f, 0, workers, workers * 4, 1.5, 448 * Mb),
            HardwareTier.Mid => new(tier, 10, 1f, 0.5f, 0, workers, workers * 4, 2.5, 544 * Mb),
            _ => new(tier, 12, 1f, 0.6f, 4, workers, workers * 4, 4.0, 1024 * Mb)
        };
    }
}
