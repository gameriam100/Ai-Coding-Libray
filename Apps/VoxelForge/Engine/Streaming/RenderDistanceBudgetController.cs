using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Streaming;

public enum RenderResourcePressure : byte
{
    Normal = 0,
    Constrained = 1,
    Critical = 2,
    AllocationBackoff = 3
}

public readonly record struct RenderResourceTelemetry
{
    public RenderResourceTelemetry(
        long gpuBudgetBytes,
        long gpuResidentBytes,
        long gpuPendingUploadBytes,
        long ramBudgetBytes,
        long ramResidentBytes,
        long estimatedFarTileGpuBytes,
        long estimatedFarTileRamBytes,
        long estimatedNearChunkGpuBytes,
        long estimatedNearChunkRamBytes,
        long configuredUploadLimitBytesPerFrame,
        int gpuAllocationFailuresSinceSample,
        double averageFrameTimeMilliseconds,
        double targetFrameTimeMilliseconds)
    {
        if (gpuBudgetBytes <= 0 || gpuResidentBytes < 0 || gpuPendingUploadBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(gpuBudgetBytes));
        if (ramBudgetBytes <= 0 || ramResidentBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(ramBudgetBytes));
        if (estimatedFarTileGpuBytes <= 0 || estimatedFarTileRamBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(estimatedFarTileGpuBytes));
        if (estimatedNearChunkGpuBytes <= 0 || estimatedNearChunkRamBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(estimatedNearChunkGpuBytes));
        if (configuredUploadLimitBytesPerFrame < 0)
            throw new ArgumentOutOfRangeException(nameof(configuredUploadLimitBytesPerFrame));
        if (gpuAllocationFailuresSinceSample < 0)
            throw new ArgumentOutOfRangeException(nameof(gpuAllocationFailuresSinceSample));
        if (!double.IsFinite(averageFrameTimeMilliseconds) || averageFrameTimeMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(averageFrameTimeMilliseconds));
        if (!double.IsFinite(targetFrameTimeMilliseconds) || targetFrameTimeMilliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetFrameTimeMilliseconds));

        GpuBudgetBytes = gpuBudgetBytes;
        GpuResidentBytes = gpuResidentBytes;
        GpuPendingUploadBytes = gpuPendingUploadBytes;
        RamBudgetBytes = ramBudgetBytes;
        RamResidentBytes = ramResidentBytes;
        EstimatedFarTileGpuBytes = estimatedFarTileGpuBytes;
        EstimatedFarTileRamBytes = estimatedFarTileRamBytes;
        EstimatedNearChunkGpuBytes = estimatedNearChunkGpuBytes;
        EstimatedNearChunkRamBytes = estimatedNearChunkRamBytes;
        ConfiguredUploadLimitBytesPerFrame = configuredUploadLimitBytesPerFrame;
        GpuAllocationFailuresSinceSample = gpuAllocationFailuresSinceSample;
        AverageFrameTimeMilliseconds = averageFrameTimeMilliseconds;
        TargetFrameTimeMilliseconds = targetFrameTimeMilliseconds;
    }

    public long GpuBudgetBytes { get; }
    public long GpuResidentBytes { get; }
    public long GpuPendingUploadBytes { get; }
    public long RamBudgetBytes { get; }
    public long RamResidentBytes { get; }
    public long EstimatedFarTileGpuBytes { get; }
    public long EstimatedFarTileRamBytes { get; }
    public long EstimatedNearChunkGpuBytes { get; }
    public long EstimatedNearChunkRamBytes { get; }
    public long ConfiguredUploadLimitBytesPerFrame { get; }
    public int GpuAllocationFailuresSinceSample { get; }
    public double AverageFrameTimeMilliseconds { get; }
    public double TargetFrameTimeMilliseconds { get; }
}

public readonly record struct RenderDistanceBudgetDecision(
    int RequestedRadiusChunks,
    int CurrentRadiusChunks,
    int MaximumRadiusChunks,
    int FarModelTileAdmissions,
    double MaximumExpansionTilesPerSecond,
    long GpuHeadroomBytes,
    long ProtectedGpuReserveBytes,
    long RamHeadroomBytes,
    long ProtectedRamReserveBytes,
    long MaximumUploadBytesThisFrame,
    bool AllowNearChunkPreparation,
    bool AllowFarModelGeneration,
    bool ExpansionPaused,
    RenderResourcePressure Pressure,
    string Reason);

public sealed class RenderDistanceBudgetController
{
    private const long Mb = 1024L * 1024L;
    private const long MinimumGpuReserveBytes = 32L * Mb;
    private const long MinimumRamReserveBytes = 64L * Mb;
    private const double GpuReserveRatio = 0.20;
    private const double RamReserveRatio = 0.10;
    private const double MaximumBurstTiles = 2.0;
    private const int MaximumAdmissionsPerUpdate = 4;
    private static readonly TimeSpan AllocationFailureHold = TimeSpan.FromSeconds(2);

    private readonly object _sync = new();
    private double _expansionTokens;
    private TimeSpan _allocationFailureHold;
    private int _allocationFailureStreak;
    private int _admissionsRemaining;
    private int _nearChunkAdmissionsRemaining;
    private double _nearChunkTokens;
    private bool _nearChunkPreparationAllowed;
    private long _nearUploadBytesRemaining;
    private long _farUploadBytesRemaining;

    public RenderDistanceBudgetDecision Update(
        RenderResourceTelemetry telemetry,
        int requestedRadiusChunks,
        int currentRadiusChunks,
        TimeSpan elapsed)
    {
        if (requestedRadiusChunks < 1)
            throw new ArgumentOutOfRangeException(nameof(requestedRadiusChunks));
        if (currentRadiusChunks < 0)
            throw new ArgumentOutOfRangeException(nameof(currentRadiusChunks));
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));

        long gpuCommitted = SaturatingAdd(telemetry.GpuResidentBytes, telemetry.GpuPendingUploadBytes);
        long gpuHeadroom = Math.Max(0, telemetry.GpuBudgetBytes - gpuCommitted);
        long ramHeadroom = Math.Max(0, telemetry.RamBudgetBytes - telemetry.RamResidentBytes);

        long gpuReserve = Math.Min(
            telemetry.GpuBudgetBytes,
            Math.Max(MinimumGpuReserveBytes,
                (long)Math.Ceiling(telemetry.GpuBudgetBytes * GpuReserveRatio)));
        long ramReserve = Math.Min(
            telemetry.RamBudgetBytes,
            Math.Max(MinimumRamReserveBytes,
                Math.Max(
                    (long)Math.Ceiling(telemetry.RamBudgetBytes * RamReserveRatio),
                    SaturatingMultiply(telemetry.EstimatedNearChunkRamBytes, 2))));

        long gpuForFarWork = Math.Max(0, gpuHeadroom - Math.Max(
            gpuReserve,
            SaturatingMultiply(telemetry.EstimatedNearChunkGpuBytes, 2)));
        long ramForFarWork = Math.Max(0, ramHeadroom - ramReserve);

        bool nearChunkCapacityAvailable =
            gpuHeadroom >= telemetry.EstimatedNearChunkGpuBytes &&
            ramHeadroom >= telemetry.EstimatedNearChunkRamBytes;

        double gpuHeadroomRatio = gpuForFarWork / (double)telemetry.GpuBudgetBytes;
        double ramHeadroomRatio = ramForFarWork / (double)telemetry.RamBudgetBytes;
        double availableRatio = Math.Clamp(Math.Min(gpuHeadroomRatio, ramHeadroomRatio), 0, 1);

        double frameMultiplier = telemetry.AverageFrameTimeMilliseconds /
            telemetry.TargetFrameTimeMilliseconds;
        double frameRateScale = frameMultiplier switch
        {
            >= 1.75 => 0.0,
            >= 1.50 => 0.20,
            >= 1.25 => 0.45,
            >= 1.10 => 0.70,
            _ => 1.0
        };

        double rate = availableRatio switch
        {
            < 0.08 => 0.0,
            < 0.18 => 0.25,
            < 0.32 => 0.75,
            < 0.50 => 1.5,
            _ => 3.0
        };
        rate *= frameRateScale;

        double nearHeadroomRatio = Math.Clamp(
            Math.Min(
                gpuHeadroom / (double)telemetry.GpuBudgetBytes,
                ramHeadroom / (double)telemetry.RamBudgetBytes),
            0,
            1);
        double nearChunkRate = nearHeadroomRatio switch
        {
            < 0.02 => 0.25,
            < 0.08 => 0.5,
            < 0.18 => 1.0,
            < 0.32 => 2.0,
            < 0.50 => 4.0,
            _ => 8.0
        };
        nearChunkRate *= frameRateScale;

        RenderResourcePressure pressure = availableRatio switch
        {
            < 0.08 => RenderResourcePressure.Critical,
            < 0.32 => RenderResourcePressure.Constrained,
            _ => RenderResourcePressure.Normal
        };

        lock (_sync)
        {
            if (telemetry.GpuAllocationFailuresSinceSample > 0)
            {
                _allocationFailureStreak = Math.Min(8,
                    _allocationFailureStreak + telemetry.GpuAllocationFailuresSinceSample);
                double holdSeconds = AllocationFailureHold.TotalSeconds *
                    Math.Pow(2, Math.Min(3, _allocationFailureStreak - 1));
                _allocationFailureHold = TimeSpan.FromSeconds(holdSeconds);
                _expansionTokens = 0;
            }
            else if (_allocationFailureHold > TimeSpan.Zero)
            {
                _allocationFailureHold = _allocationFailureHold > elapsed
                    ? _allocationFailureHold - elapsed
                    : TimeSpan.Zero;
            }
            else
            {
                _allocationFailureStreak = 0;
            }

            if (_allocationFailureHold > TimeSpan.Zero)
            {
                rate = 0;
                nearChunkRate = 0;
                pressure = RenderResourcePressure.AllocationBackoff;
            }

            if (currentRadiusChunks >= requestedRadiusChunks)
            {
                _expansionTokens = 0;
            }
            else
            {
                _expansionTokens = Math.Min(
                    MaximumBurstTiles,
                    _expansionTokens + rate * elapsed.TotalSeconds);
            }

            long gpuTileCapacity = gpuForFarWork / telemetry.EstimatedFarTileGpuBytes;
            long ramTileCapacity = ramForFarWork / telemetry.EstimatedFarTileRamBytes;
            int resourceSlots = (int)Math.Min(
                MaximumAdmissionsPerUpdate,
                Math.Min(gpuTileCapacity, ramTileCapacity));
            int tokenSlots = (int)Math.Min(MaximumAdmissionsPerUpdate, Math.Floor(_expansionTokens));
            int admissions = Math.Min(resourceSlots, tokenSlots);

            if (_allocationFailureHold > TimeSpan.Zero ||
                telemetry.GpuAllocationFailuresSinceSample > 0)
                admissions = 0;

            _expansionTokens = Math.Max(0, _expansionTokens - admissions);
            _admissionsRemaining = admissions;

            bool canExpand = admissions > 0;
            int radiusStep = WorldRegionCoordinate.ChunksPerEdge;
            int maximumRadius = canExpand
                ? Math.Min(requestedRadiusChunks, checked(currentRadiusChunks + radiusStep))
                : Math.Min(requestedRadiusChunks, currentRadiusChunks);

            _nearChunkPreparationAllowed = nearChunkCapacityAvailable &&
                pressure != RenderResourcePressure.AllocationBackoff;
            _nearChunkTokens = _nearChunkPreparationAllowed
                ? Math.Min(4.0, _nearChunkTokens + nearChunkRate * elapsed.TotalSeconds)
                : 0;
            _nearChunkAdmissionsRemaining = (int)Math.Floor(_nearChunkTokens);
            _nearChunkTokens -= _nearChunkAdmissionsRemaining;

            long nearUploadBudget = _nearChunkPreparationAllowed && _nearChunkAdmissionsRemaining > 0
                ? Math.Min(telemetry.ConfiguredUploadLimitBytesPerFrame / 2,
                    telemetry.EstimatedNearChunkGpuBytes)
                : 0;
            long farUploadBudget = canExpand
                ? Math.Min(
                    Math.Max(0, telemetry.ConfiguredUploadLimitBytesPerFrame - nearUploadBudget),
                    gpuForFarWork)
                : 0;
            _nearUploadBytesRemaining = nearUploadBudget;
            _farUploadBytesRemaining = farUploadBudget;
            long uploadBudget = SaturatingAdd(nearUploadBudget, farUploadBudget);

            string reason = pressure switch
            {
                RenderResourcePressure.AllocationBackoff => "GPU allocation refusal: distant expansion paused while existing chunks are retained.",
                RenderResourcePressure.Critical => "Resource headroom is below the far-streaming reserve; no new distant tiles admitted.",
                RenderResourcePressure.Constrained => "Low resource headroom: far model expansion is rate-limited.",
                _ when frameRateScale < 1 => "Frame time is above target: distant expansion is throttled.",
                _ => "Resource headroom is sufficient for limited far-tile expansion."
            };

            return new RenderDistanceBudgetDecision(
                requestedRadiusChunks,
                currentRadiusChunks,
                maximumRadius,
                admissions,
                rate,
                gpuHeadroom,
                gpuReserve,
                ramHeadroom,
                ramReserve,
                uploadBudget,
                _nearChunkPreparationAllowed && _nearChunkAdmissionsRemaining > 0,
                admissions > 0,
                admissions == 0 && currentRadiusChunks < requestedRadiusChunks,
                pressure,
                reason);
        }
    }

    public bool TryConsumeFarModelTileAdmission()
    {
        lock (_sync)
        {
            if (_admissionsRemaining <= 0)
                return false;
            _admissionsRemaining--;
            return true;
        }
    }

    public int FarModelTileAdmissionsRemaining
    {
        get { lock (_sync) return _admissionsRemaining; }
    }

    public bool AllowNearChunkPreparation
    {
        get { lock (_sync) return _nearChunkPreparationAllowed && _nearChunkAdmissionsRemaining > 0; }
    }

    public bool TryConsumeNearChunkAdmission()
    {
        lock (_sync)
        {
            if (!_nearChunkPreparationAllowed || _nearChunkAdmissionsRemaining <= 0)
                return false;
            _nearChunkAdmissionsRemaining--;
            return true;
        }
    }

    public void ReturnNearChunkAdmission()
    {
        lock (_sync)
        {
            if (_nearChunkPreparationAllowed)
                _nearChunkAdmissionsRemaining = Math.Min(4, _nearChunkAdmissionsRemaining + 1);
        }
    }

    public void ReturnFarModelTileAdmission()
    {
        lock (_sync)
            _admissionsRemaining = Math.Min(MaximumAdmissionsPerUpdate, _admissionsRemaining + 1);
    }

    public bool TryConsumeGpuUploadBytes(long bytes, bool nearChunk)
    {
        if (bytes < 0)
            throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (_sync)
        {
            ref long remaining = ref (nearChunk
                ? ref _nearUploadBytesRemaining
                : ref _farUploadBytesRemaining);
            if (bytes > remaining)
                return false;
            remaining -= bytes;
            return true;
        }
    }

    public long NearGpuUploadBytesRemaining
    {
        get { lock (_sync) return _nearUploadBytesRemaining; }
    }

    public long FarGpuUploadBytesRemaining
    {
        get { lock (_sync) return _farUploadBytesRemaining; }
    }

    public long GpuUploadBytesRemaining
    {
        get { lock (_sync) return SaturatingAdd(_nearUploadBytesRemaining, _farUploadBytesRemaining); }
    }

    private static long SaturatingAdd(long a, long b)
    {
        if (a > long.MaxValue - b)
            return long.MaxValue;
        return a + b;
    }

    private static long SaturatingMultiply(long value, int multiplier)
    {
        if (value <= 0)
            return 0;
        return value > long.MaxValue / multiplier
            ? long.MaxValue
            : value * multiplier;
    }
}
