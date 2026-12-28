using VoxelForge.Engine.Streaming;

namespace VoxelForge.Native;

internal static class NewEngineRenderDistanceBudgetDiagnostics
{
    public static void RunAll()
    {
        PreservesConfiguredGpuHeadroom();
        SlowsExpansionNearGpuLimit();
        PausesAfterGpuAllocationFailure();
        FrameTimeReducesExpansionRate();
        RamPressureAlsoLimitsFarWork();
        AdmissionsAreConsumedOnce();
        UploadBudgetIsConsumedOnce();
    }

    private static void PreservesConfiguredGpuHeadroom()
    {
        var governor = new RenderDistanceBudgetController();
        RenderResourceTelemetry telemetry = CreateTelemetry();
        RenderDistanceBudgetDecision decision = governor.Update(
            telemetry, requestedRadiusChunks: 32, currentRadiusChunks: 4, TimeSpan.FromSeconds(1));

        long committedAfterAdmission = telemetry.GpuResidentBytes +
            telemetry.GpuPendingUploadBytes +
            decision.ProtectedGpuReserveBytes +
            decision.FarModelTileAdmissions * telemetry.EstimatedFarTileGpuBytes;

        Check(committedAfterAdmission <= telemetry.GpuBudgetBytes,
            "Far model admissions consumed the protected GPU headroom.");
        Check(decision.MaximumUploadBytesThisFrame <= telemetry.ConfiguredUploadLimitBytesPerFrame,
            "The governor increased the configured per-frame upload limit.");
        Check(decision.MaximumRadiusChunks <= 6,
            "One update expanded the render radius by more than one 2-chunk tile band.");
    }

    private static void SlowsExpansionNearGpuLimit()
    {
        var governor = new RenderDistanceBudgetController();
        RenderResourceTelemetry telemetry = CreateTelemetry(
            gpuResidentBytes: 900 * Mb,
            gpuBudgetBytes: 1024 * Mb,
            gpuPendingUploadBytes: 4 * Mb);

        RenderDistanceBudgetDecision decision = governor.Update(
            telemetry, requestedRadiusChunks: 32, currentRadiusChunks: 8, TimeSpan.FromSeconds(5));

        Check(decision.FarModelTileAdmissions == 0, "Far models were admitted inside the protected GPU reserve.");
        Check(decision.MaximumRadiusChunks == 8, "Render distance expanded with insufficient GPU headroom.");
        Check(decision.ExpansionPaused, "The decision did not report a paused expansion.");
        Check(decision.AllowNearChunkPreparation && governor.AllowNearChunkPreparation,
            "The reserve blocked a small nearby chunk despite sufficient near capacity.");
        Check(governor.TryConsumeNearChunkAdmission(),
            "Nearby chunk admission was not prioritized while far expansion was paused.");
    }

    private static void PausesAfterGpuAllocationFailure()
    {
        var governor = new RenderDistanceBudgetController();
        RenderResourceTelemetry failed = CreateTelemetry(gpuAllocationFailures: 1);

        RenderDistanceBudgetDecision first = governor.Update(
            failed, requestedRadiusChunks: 32, currentRadiusChunks: 4, TimeSpan.FromMilliseconds(100));
        Check(first.Pressure == RenderResourcePressure.AllocationBackoff &&
              first.FarModelTileAdmissions == 0 &&
              !first.AllowNearChunkPreparation,
            "A GPU allocation failure did not immediately pause new GPU work.");

        RenderResourceTelemetry normal = CreateTelemetry();
        RenderDistanceBudgetDecision held = governor.Update(
            normal, requestedRadiusChunks: 32, currentRadiusChunks: 4, TimeSpan.FromSeconds(1));
        Check(held.Pressure == RenderResourcePressure.AllocationBackoff &&
              held.FarModelTileAdmissions == 0,
            "Allocation failure backoff ended too early.");

        RenderDistanceBudgetDecision recovered = governor.Update(
            normal, requestedRadiusChunks: 32, currentRadiusChunks: 4, TimeSpan.FromSeconds(2));
        Check(recovered.Pressure != RenderResourcePressure.AllocationBackoff,
            "Allocation failure backoff did not recover after the hold period.");
    }

    private static void FrameTimeReducesExpansionRate()
    {
        var normalGovernor = new RenderDistanceBudgetController();
        var slowGovernor = new RenderDistanceBudgetController();

        RenderDistanceBudgetDecision normal = normalGovernor.Update(
            CreateTelemetry(averageFrameTime: 8, targetFrameTime: 16.67),
            32, 4, TimeSpan.FromSeconds(1));
        RenderDistanceBudgetDecision slow = slowGovernor.Update(
            CreateTelemetry(averageFrameTime: 30, targetFrameTime: 16.67),
            32, 4, TimeSpan.FromSeconds(1));

        Check(slow.MaximumExpansionTilesPerSecond < normal.MaximumExpansionTilesPerSecond,
            "Poor frame pacing did not reduce render-distance expansion speed.");
        Check(slow.FarModelTileAdmissions <= normal.FarModelTileAdmissions,
            "Poor frame pacing admitted more far tiles than healthy frame pacing.");
    }

    private static void RamPressureAlsoLimitsFarWork()
    {
        var governor = new RenderDistanceBudgetController();
        RenderResourceTelemetry telemetry = CreateTelemetry(
            ramResidentBytes: 970 * Mb,
            ramBudgetBytes: 1024 * Mb);

        RenderDistanceBudgetDecision decision = governor.Update(
            telemetry, requestedRadiusChunks: 32, currentRadiusChunks: 12, TimeSpan.FromSeconds(5));
        Check(decision.FarModelTileAdmissions == 0, "Far model expansion ignored RAM pressure.");
        Check(decision.MaximumRadiusChunks == 12, "Render distance expanded while RAM reserve was exhausted.");
    }

    private static void AdmissionsAreConsumedOnce()
    {
        var governor = new RenderDistanceBudgetController();
        governor.Update(CreateTelemetry(), 32, 0, TimeSpan.FromSeconds(2));
        int remaining = governor.FarModelTileAdmissionsRemaining;
        Check(remaining > 0, "No far tile admission was granted with ample resources.");

        int consumed = 0;
        while (governor.TryConsumeFarModelTileAdmission())
            consumed++;

        Check(consumed == remaining && !governor.TryConsumeFarModelTileAdmission(),
            "Far tile admissions were not one-use bounded slots.");
    }

    private static void UploadBudgetIsConsumedOnce()
    {
        var governor = new RenderDistanceBudgetController();
        RenderDistanceBudgetDecision decision = governor.Update(
            CreateTelemetry(configuredUploadLimit: 8 * Mb),
            requestedRadiusChunks: 32,
            currentRadiusChunks: 0,
            elapsed: TimeSpan.FromSeconds(2));

        Check(decision.MaximumUploadBytesThisFrame <= 8 * Mb,
            "The governor expanded the configured upload limit.");
        long remaining = governor.GpuUploadBytesRemaining;
        Check(remaining == decision.MaximumUploadBytesThisFrame,
            "The upload token budget does not match the decision.");
        Check(governor.NearGpuUploadBytesRemaining == 4 * Mb,
            "The near ring did not receive its reserved upload share.");
        Check(governor.TryConsumeGpuUploadBytes(4 * Mb, nearChunk: true),
            "A near-chunk upload within the current-frame allowance was rejected.");
        Check(!governor.TryConsumeGpuUploadBytes(1, nearChunk: true),
            "The upload scheduler allowed a near chunk to exceed its frame share.");
        Check(governor.FarGpuUploadBytesRemaining <= 4 * Mb,
            "Far uploads consumed the near chunk upload reserve.");
        Check(governor.GpuUploadBytesRemaining == remaining - 4 * Mb,
            "Upload byte accounting was not decremented correctly.");
    }

    private static RenderResourceTelemetry CreateTelemetry(
        long gpuBudgetBytes = 1024 * Mb,
        long gpuResidentBytes = 200 * Mb,
        long gpuPendingUploadBytes = 16 * Mb,
        long ramBudgetBytes = 8192 * Mb,
        long ramResidentBytes = 2048 * Mb,
        int gpuAllocationFailures = 0,
        double averageFrameTime = 12,
        double targetFrameTime = 16.67,
        long configuredUploadLimit = 8 * Mb) =>
        new(
            gpuBudgetBytes,
            gpuResidentBytes,
            gpuPendingUploadBytes,
            ramBudgetBytes,
            ramResidentBytes,
            estimatedFarTileGpuBytes: 64 * Mb,
            estimatedFarTileRamBytes: 32 * Mb,
            estimatedNearChunkGpuBytes: 8 * Mb,
            estimatedNearChunkRamBytes: 8 * Mb,
            configuredUploadLimitBytesPerFrame: configuredUploadLimit,
            gpuAllocationFailuresSinceSample: gpuAllocationFailures,
            averageFrameTimeMilliseconds: averageFrameTime,
            targetFrameTimeMilliseconds: targetFrameTime);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private const long Mb = 1024L * 1024L;
}
