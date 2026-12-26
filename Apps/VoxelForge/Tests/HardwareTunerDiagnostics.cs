namespace VoxelForge.Native;

[RegressionSuite]
internal static class HardwareTunerDiagnostics
{
    private const long Gb = 1024L * 1024L * 1024L;

    public static void RunAll()
    {
        Tier(HardwareTier.High, "NVIDIA GeForce RTX 3060 Ti/PCIe/SSE2", 8 * Gb, 12, 32 * Gb);
        Tier(HardwareTier.Mid, "Intel(R) Iris(R) Xe Graphics", 128L * 1024 * 1024, 8, 16 * Gb);
        Tier(HardwareTier.Low, "Intel(R) UHD Graphics 620", 128L * 1024 * 1024, 8, 16 * Gb);
        Tier(HardwareTier.Low, "Intel(R) Iris(R) Xe Graphics", 0, 8, 6 * Gb);
        Tier(HardwareTier.Low, "NVIDIA GeForce GT 710", Gb, 8, 16 * Gb);
        Tier(HardwareTier.Low, "NVIDIA GeForce RTX 3060", 12 * Gb, 4, 16 * Gb);
        Tier(HardwareTier.Mid, "Intel(R) Arc(TM) Graphics", 128L * 1024 * 1024, 16, 16 * Gb);
        Tier(HardwareTier.Mid, "Intel(R) Arc(TM) 140V GPU (16GB)", 128L * 1024 * 1024, 8, 16 * Gb);
        Tier(HardwareTier.High, "Intel(R) Arc(TM) B580 Graphics", 12 * Gb, 12, 32 * Gb);
        Tier(HardwareTier.Low, "Intel(R) Arc(TM) A310 Graphics", Gb, 8, 16 * Gb);
        Tier(HardwareTier.Mid, "Intel(R) Arc(TM) B390 GPU", 128L * 1024 * 1024, 16, 32 * Gb);
        Tier(HardwareTier.Mid, "Intel(R) Arc(TM) B370 GPU", 128L * 1024 * 1024, 16, 32 * Gb);
        Require(HardwareTuner.MigratePreset("Low", 4) == "Auto" && HardwareTuner.MigratePreset("Low", 5) == "Low" &&
            HardwareTuner.MigratePreset("High", 4) == "High" && HardwareTuner.MigratePreset("Custom", 0) == "Custom",
            "Only the old default preset is replaced, once.");
        Tier(HardwareTier.Mid, "AMD Radeon(TM) Graphics", 0, 16, 32 * Gb);
        Tier(HardwareTier.Mid, "", 0, 16, 32 * Gb);
        Require(HardwareTuner.Classify(new HardwareInfo("llvmpipe", 0, 16, 32 * Gb, true)) == HardwareTier.Low,
            "Software rendering is always Low.");

        HardwareTuning low = HardwareTuner.Tune(new HardwareInfo("Intel(R) UHD Graphics", 0, 8, 8 * Gb));
        HardwareTuning mid = HardwareTuner.Tune(new HardwareInfo("Intel(R) Iris(R) Xe Graphics", 0, 8, 16 * Gb));
        HardwareTuning high = HardwareTuner.Tune(new HardwareInfo("NVIDIA GeForce RTX 3060 Ti", 8 * Gb, 16, 32 * Gb));
        Require(low.StaticRenderScale == 0.75f && mid.StaticRenderScale == 1f && high.StaticRenderScale == 1f,
            "Only Low renders below native resolution.");
        Require(low.UploadMilliseconds == 1.5 && mid.UploadMilliseconds == 2.5 && high.UploadMilliseconds == 4,
            "Upload time caps follow the tier.");
        Require(low.MeshWorkers == 2 && mid.MeshWorkers == 4 && high.MeshWorkers == 8 &&
            high.LoadsInFlight == 32, "Workers and loads in flight follow the tier.");
        Require(HardwareTuner.Tune(new HardwareInfo("", 0, 1, 0)).MeshWorkers == 1, "At least one worker.");
        Require(low.GpuLimitBytes < mid.GpuLimitBytes && mid.GpuLimitBytes < high.GpuLimitBytes &&
            low.RenderDistanceChunks < high.RenderDistanceChunks && low.AntiAliasingSamples == 0,
            "Limits grow with the tier.");
    }

    private static void Tier(HardwareTier expected, string gpu, long vram, int cores, long ram)
    {
        HardwareTier actual = HardwareTuner.Classify(new HardwareInfo(gpu, vram, cores, ram));
        Require(actual == expected, $"{gpu} ({cores} cores, {ram / Gb} GB) was {actual}, expected {expected}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
