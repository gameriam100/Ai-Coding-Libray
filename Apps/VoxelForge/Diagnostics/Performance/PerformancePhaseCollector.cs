using System.Diagnostics;
using System.Threading;

namespace VoxelForge.Native;

internal readonly record struct PerformancePhaseSnapshot(
    double SimulationAverageMs, double SimulationMaximumMs, int SimulationSamples, int ActiveSimulationSamples,
    double ChunkMeshBuildAverageMs, double ChunkMeshBuildMaximumMs, int ChunkMeshBuildSamples,
    double ChunkMeshQueueAverageMs, double ChunkMeshQueueMaximumMs, int ChunkMeshQueueSamples,
    double GridPreparationAverageMs, double GridPreparationMaximumMs, int GridPreparationSamples,
    double RenderSnapshotPreparationAverageMs, double RenderSnapshotPreparationMaximumMs, int RenderSnapshotPreparationSamples,
    double DispatcherLatenessAverageMs, double DispatcherLatenessMaximumMs, int DispatcherProbeSamples,
    double WpfCallbackAverageMs, double WpfCallbackMaximumMs, int WpfCallbackSamples,
    double FrameIntervalAverageMs, double FrameIntervalMaximumMs, int FrameIntervalSamples,
    double CpuRenderAverageMs, double CpuRenderMaximumMs, int CpuRenderSamples,
    long ChunkMeshAllocatedBytes, long ChunkMeshInputCells, int ChunkMeshPeakWorkers,
    long LayoutUpdatedCount,
    double CameraUpdateAverageMs, double CameraUpdateMaximumMs, int CameraUpdateSamples,
    double EditTickAverageMs, double EditTickMaximumMs, int EditTickSamples,
    double ParticleTickAverageMs, double ParticleTickMaximumMs, int ParticleTickSamples,
    double ChunkVisibilityAverageMs, double ChunkVisibilityMaximumMs, int ChunkVisibilitySamples,
    double AutosaveSnapshotAverageMs, double AutosaveSnapshotMaximumMs, int AutosaveSnapshotSamples,
    double AutosaveWriteAverageMs, double AutosaveWriteMaximumMs, int AutosaveWriteSamples,
    double PreviewRaycastAverageMs, double PreviewRaycastMaximumMs, int PreviewRaycastSamples,
    double PreviewUpdateAverageMs, double PreviewUpdateMaximumMs, int PreviewUpdateSamples);

/// <summary>
/// Collects inexpensive timing counters from simulation, mesh/grid workers, and WPF.
/// Producers use atomic counters only; no UI or renderer thread waits on a measurement lock.
/// </summary>
internal readonly record struct DispatcherQueueWaitSummary(double AverageMilliseconds, double MaximumMilliseconds, int Samples);

internal sealed class PerformancePhaseCollector
{
    private int _enabled;
    private long _simulationTicks, _simulationMaximumTicks;

    public void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled ? 1 : 0);
    private bool IsEnabled => Volatile.Read(ref _enabled) != 0;
    private int _simulationSamples, _activeSimulationSamples;
    private long _chunkMeshBuildTicks, _chunkMeshBuildMaximumTicks;
    private int _chunkMeshBuildSamples;
    private long _chunkMeshQueueTicks, _chunkMeshQueueMaximumTicks;
    private int _chunkMeshQueueSamples;
    private long _gridPreparationTicks, _gridPreparationMaximumTicks;
    private int _gridPreparationSamples;
    private long _renderSnapshotPreparationTicks, _renderSnapshotPreparationMaximumTicks;
    private int _renderSnapshotPreparationSamples;
    private long _dispatcherLatenessTicks, _dispatcherLatenessMaximumTicks;
    private int _dispatcherProbeSamples;
    private long _dispatcherBenchmarkTotalTicks, _dispatcherBenchmarkMaximumTicks;
    private int _dispatcherBenchmarkSamples;
    private long _dispatcherBackgroundTotalTicks, _dispatcherBackgroundMaximumTicks;
    private int _dispatcherBackgroundSamples;
    private long _wpfCallbackTicks, _wpfCallbackMaximumTicks;
    private int _wpfCallbackSamples;
    private long _frameIntervalTicks, _frameIntervalMaximumTicks;
    private int _frameIntervalSamples;
    private long _cpuRenderTicks, _cpuRenderMaximumTicks;
    private int _cpuRenderSamples;
    private long _chunkMeshAllocatedBytes, _chunkMeshInputCells;
    private int _chunkMeshPeakWorkers;
    private long _layoutUpdatedCount;
    private long _cameraUpdateTicks, _cameraUpdateMaximumTicks;
    private int _cameraUpdateSamples;
    private long _editTickTicks, _editTickMaximumTicks;
    private int _editTickSamples;
    private long _particleTickTicks, _particleTickMaximumTicks;
    private int _particleTickSamples;
    private long _chunkVisibilityTicks, _chunkVisibilityMaximumTicks;
    private int _chunkVisibilitySamples;
    private long _autosaveSnapshotTicks, _autosaveSnapshotMaximumTicks;
    private int _autosaveSnapshotSamples;
    private long _autosaveWriteTicks, _autosaveWriteMaximumTicks;
    private int _autosaveWriteSamples;
    private long _previewRaycastTicks, _previewRaycastMaximumTicks;
    private int _previewRaycastSamples;
    private long _previewUpdateTicks, _previewUpdateMaximumTicks;
    private int _previewUpdateSamples;

    public void RecordSimulation(double milliseconds, bool active)
    {
        if (!IsEnabled) return;
        long ticks = ToStopwatchTicks(milliseconds);
        Interlocked.Add(ref _simulationTicks, ticks);
        Interlocked.Increment(ref _simulationSamples);
        if (active) Interlocked.Increment(ref _activeSimulationSamples);
        AtomicMax(ref _simulationMaximumTicks, ticks);
    }

    public void RecordRenderFrame(double callbackIntervalMilliseconds, double cpuRenderMilliseconds)
    {
        if (!IsEnabled) return;
        Record(callbackIntervalMilliseconds, ref _frameIntervalTicks, ref _frameIntervalMaximumTicks, ref _frameIntervalSamples);
        Record(cpuRenderMilliseconds, ref _cpuRenderTicks, ref _cpuRenderMaximumTicks, ref _cpuRenderSamples);
    }

    public void RecordChunkMeshBuild(double milliseconds, long allocatedBytes, int inputCells, int activeWorkers)
    {
        if (!IsEnabled) return;
        Record(milliseconds, ref _chunkMeshBuildTicks, ref _chunkMeshBuildMaximumTicks, ref _chunkMeshBuildSamples);
        Interlocked.Add(ref _chunkMeshAllocatedBytes, Math.Max(0, allocatedBytes));
        Interlocked.Add(ref _chunkMeshInputCells, Math.Max(0, inputCells));
        AtomicMax(ref _chunkMeshPeakWorkers, activeWorkers);
    }

    public void RecordChunkMeshQueueWait(double milliseconds)
    {
        if (!IsEnabled) return;
        Record(milliseconds,
        ref _chunkMeshQueueTicks, ref _chunkMeshQueueMaximumTicks, ref _chunkMeshQueueSamples);
    }

    public void RecordGridPreparation(double milliseconds)
    {
        if (!IsEnabled) return;
        Record(milliseconds, ref _gridPreparationTicks, ref _gridPreparationMaximumTicks, ref _gridPreparationSamples);
    }

    public void RecordRenderSnapshotPreparation(double milliseconds)
    {
        if (!IsEnabled) return;
        Record(milliseconds, ref _renderSnapshotPreparationTicks, ref _renderSnapshotPreparationMaximumTicks, ref _renderSnapshotPreparationSamples);
    }

    public void ResetDispatcherQueueWaitSummary()
    {
        Interlocked.Exchange(ref _dispatcherBenchmarkTotalTicks, 0);
        Interlocked.Exchange(ref _dispatcherBenchmarkMaximumTicks, 0);
        Interlocked.Exchange(ref _dispatcherBenchmarkSamples, 0);
        Interlocked.Exchange(ref _dispatcherBackgroundTotalTicks, 0);
        Interlocked.Exchange(ref _dispatcherBackgroundMaximumTicks, 0);
        Interlocked.Exchange(ref _dispatcherBackgroundSamples, 0);
    }

    public DispatcherQueueWaitSummary GetDispatcherQueueWaitSummary()
    {
        long total = Interlocked.Read(ref _dispatcherBenchmarkTotalTicks);
        long maximum = Interlocked.Read(ref _dispatcherBenchmarkMaximumTicks);
        int samples = Volatile.Read(ref _dispatcherBenchmarkSamples);
        return new DispatcherQueueWaitSummary(
            samples == 0 ? 0 : ToMilliseconds(total) / samples,
            ToMilliseconds(maximum),
            samples);
    }

    public DispatcherQueueWaitSummary GetDispatcherBackgroundQueueWaitSummary()
    {
        long total = Interlocked.Read(ref _dispatcherBackgroundTotalTicks);
        long maximum = Interlocked.Read(ref _dispatcherBackgroundMaximumTicks);
        int samples = Volatile.Read(ref _dispatcherBackgroundSamples);
        return new DispatcherQueueWaitSummary(
            samples == 0 ? 0 : ToMilliseconds(total) / samples,
            ToMilliseconds(maximum),
            samples);
    }

    public void RecordDispatcherBackgroundLateness(double milliseconds)
    {
        if (!IsEnabled) return;
        long ticks = ToStopwatchTicks(milliseconds);
        Interlocked.Add(ref _dispatcherBackgroundTotalTicks, ticks);
        Interlocked.Increment(ref _dispatcherBackgroundSamples);
        AtomicMax(ref _dispatcherBackgroundMaximumTicks, ticks);
    }

    public void RecordDispatcherLateness(double milliseconds)
    {
        if (!IsEnabled) return;
        long ticks = ToStopwatchTicks(milliseconds);
        Record(milliseconds, ref _dispatcherLatenessTicks, ref _dispatcherLatenessMaximumTicks, ref _dispatcherProbeSamples);
        Interlocked.Add(ref _dispatcherBenchmarkTotalTicks, ticks);
        Interlocked.Increment(ref _dispatcherBenchmarkSamples);
        AtomicMax(ref _dispatcherBenchmarkMaximumTicks, ticks);
    }

    public void RecordWpfCallback(double milliseconds)
    {
        if (!IsEnabled) return;
        Record(milliseconds, ref _wpfCallbackTicks, ref _wpfCallbackMaximumTicks, ref _wpfCallbackSamples);
    }

    public void RecordLayoutUpdated()
    {
        if (!IsEnabled) return;
        Interlocked.Increment(ref _layoutUpdatedCount);
    }

    public void RecordCameraUpdate(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _cameraUpdateTicks, ref _cameraUpdateMaximumTicks, ref _cameraUpdateSamples);
    }

    public void RecordEditTick(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _editTickTicks, ref _editTickMaximumTicks, ref _editTickSamples);
    }

    public void RecordParticleTick(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _particleTickTicks, ref _particleTickMaximumTicks, ref _particleTickSamples);
    }

    public void RecordChunkVisibility(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _chunkVisibilityTicks, ref _chunkVisibilityMaximumTicks, ref _chunkVisibilitySamples);
    }

    public void RecordAutosaveSnapshotPreparation(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _autosaveSnapshotTicks, ref _autosaveSnapshotMaximumTicks, ref _autosaveSnapshotSamples);
    }

    public void RecordAutosaveBackgroundWrite(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _autosaveWriteTicks, ref _autosaveWriteMaximumTicks, ref _autosaveWriteSamples);
    }

    public void RecordPreviewRaycast(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _previewRaycastTicks, ref _previewRaycastMaximumTicks, ref _previewRaycastSamples);
    }

    public void RecordPreviewUpdate(double milliseconds)
    {
        if (IsEnabled) Record(milliseconds, ref _previewUpdateTicks, ref _previewUpdateMaximumTicks, ref _previewUpdateSamples);
    }

    public PerformancePhaseSnapshot TakeWindowSnapshot()
    {
        long simulation = Interlocked.Exchange(ref _simulationTicks, 0);
        long simulationMax = Interlocked.Exchange(ref _simulationMaximumTicks, 0);
        int simulationCount = Interlocked.Exchange(ref _simulationSamples, 0);
        int activeSimulationCount = Interlocked.Exchange(ref _activeSimulationSamples, 0);
        long mesh = Interlocked.Exchange(ref _chunkMeshBuildTicks, 0);
        long meshMax = Interlocked.Exchange(ref _chunkMeshBuildMaximumTicks, 0);
        int meshCount = Interlocked.Exchange(ref _chunkMeshBuildSamples, 0);
        long queue = Interlocked.Exchange(ref _chunkMeshQueueTicks, 0);
        long queueMax = Interlocked.Exchange(ref _chunkMeshQueueMaximumTicks, 0);
        int queueCount = Interlocked.Exchange(ref _chunkMeshQueueSamples, 0);
        long grid = Interlocked.Exchange(ref _gridPreparationTicks, 0);
        long gridMax = Interlocked.Exchange(ref _gridPreparationMaximumTicks, 0);
        int gridCount = Interlocked.Exchange(ref _gridPreparationSamples, 0);
        long snapshot = Interlocked.Exchange(ref _renderSnapshotPreparationTicks, 0);
        long snapshotMax = Interlocked.Exchange(ref _renderSnapshotPreparationMaximumTicks, 0);
        int snapshotCount = Interlocked.Exchange(ref _renderSnapshotPreparationSamples, 0);
        long dispatcher = Interlocked.Exchange(ref _dispatcherLatenessTicks, 0);
        long dispatcherMax = Interlocked.Exchange(ref _dispatcherLatenessMaximumTicks, 0);
        int dispatcherCount = Interlocked.Exchange(ref _dispatcherProbeSamples, 0);
        long callback = Interlocked.Exchange(ref _wpfCallbackTicks, 0);
        long callbackMax = Interlocked.Exchange(ref _wpfCallbackMaximumTicks, 0);
        int callbackCount = Interlocked.Exchange(ref _wpfCallbackSamples, 0);
        long frameInterval = Interlocked.Exchange(ref _frameIntervalTicks, 0);
        long frameIntervalMax = Interlocked.Exchange(ref _frameIntervalMaximumTicks, 0);
        int frameIntervalCount = Interlocked.Exchange(ref _frameIntervalSamples, 0);
        long cpuRender = Interlocked.Exchange(ref _cpuRenderTicks, 0);
        long cpuRenderMax = Interlocked.Exchange(ref _cpuRenderMaximumTicks, 0);
        int cpuRenderCount = Interlocked.Exchange(ref _cpuRenderSamples, 0);
        long meshAllocated = Interlocked.Exchange(ref _chunkMeshAllocatedBytes, 0);
        long meshCells = Interlocked.Exchange(ref _chunkMeshInputCells, 0);
        int meshPeakWorkers = Interlocked.Exchange(ref _chunkMeshPeakWorkers, 0);
        long layoutCount = Interlocked.Exchange(ref _layoutUpdatedCount, 0);
        long cameraTicks = Interlocked.Exchange(ref _cameraUpdateTicks, 0);
        long cameraMax = Interlocked.Exchange(ref _cameraUpdateMaximumTicks, 0);
        int cameraCount = Interlocked.Exchange(ref _cameraUpdateSamples, 0);
        long editTicks = Interlocked.Exchange(ref _editTickTicks, 0);
        long editMax = Interlocked.Exchange(ref _editTickMaximumTicks, 0);
        int editCount = Interlocked.Exchange(ref _editTickSamples, 0);
        long particleTicks = Interlocked.Exchange(ref _particleTickTicks, 0);
        long particleMax = Interlocked.Exchange(ref _particleTickMaximumTicks, 0);
        int particleCount = Interlocked.Exchange(ref _particleTickSamples, 0);
        long visibilityTicks = Interlocked.Exchange(ref _chunkVisibilityTicks, 0);
        long visibilityMax = Interlocked.Exchange(ref _chunkVisibilityMaximumTicks, 0);
        int visibilityCount = Interlocked.Exchange(ref _chunkVisibilitySamples, 0);
        long autosaveSnapshot = Interlocked.Exchange(ref _autosaveSnapshotTicks, 0);
        long autosaveSnapshotMax = Interlocked.Exchange(ref _autosaveSnapshotMaximumTicks, 0);
        int autosaveSnapshotCount = Interlocked.Exchange(ref _autosaveSnapshotSamples, 0);
        long autosaveWrite = Interlocked.Exchange(ref _autosaveWriteTicks, 0);
        long autosaveWriteMax = Interlocked.Exchange(ref _autosaveWriteMaximumTicks, 0);
        int autosaveWriteCount = Interlocked.Exchange(ref _autosaveWriteSamples, 0);
        long previewRaycast = Interlocked.Exchange(ref _previewRaycastTicks, 0);
        long previewRaycastMax = Interlocked.Exchange(ref _previewRaycastMaximumTicks, 0);
        int previewRaycastCount = Interlocked.Exchange(ref _previewRaycastSamples, 0);
        long previewUpdate = Interlocked.Exchange(ref _previewUpdateTicks, 0);
        long previewUpdateMax = Interlocked.Exchange(ref _previewUpdateMaximumTicks, 0);
        int previewUpdateCount = Interlocked.Exchange(ref _previewUpdateSamples, 0);

        return new PerformancePhaseSnapshot(
            AverageMs(simulation, simulationCount), ToMilliseconds(simulationMax), simulationCount, activeSimulationCount,
            AverageMs(mesh, meshCount), ToMilliseconds(meshMax), meshCount,
            AverageMs(queue, queueCount), ToMilliseconds(queueMax), queueCount,
            AverageMs(grid, gridCount), ToMilliseconds(gridMax), gridCount,
            AverageMs(snapshot, snapshotCount), ToMilliseconds(snapshotMax), snapshotCount,
            AverageMs(dispatcher, dispatcherCount), ToMilliseconds(dispatcherMax), dispatcherCount,
            AverageMs(callback, callbackCount), ToMilliseconds(callbackMax), callbackCount,
            AverageMs(frameInterval, frameIntervalCount), ToMilliseconds(frameIntervalMax), frameIntervalCount,
            AverageMs(cpuRender, cpuRenderCount), ToMilliseconds(cpuRenderMax), cpuRenderCount,
            meshAllocated, meshCells, meshPeakWorkers,
            layoutCount,
            AverageMs(cameraTicks, cameraCount), ToMilliseconds(cameraMax), cameraCount,
            AverageMs(editTicks, editCount), ToMilliseconds(editMax), editCount,
            AverageMs(particleTicks, particleCount), ToMilliseconds(particleMax), particleCount,
            AverageMs(visibilityTicks, visibilityCount), ToMilliseconds(visibilityMax), visibilityCount,
            AverageMs(autosaveSnapshot, autosaveSnapshotCount), ToMilliseconds(autosaveSnapshotMax), autosaveSnapshotCount,
            AverageMs(autosaveWrite, autosaveWriteCount), ToMilliseconds(autosaveWriteMax), autosaveWriteCount,
            AverageMs(previewRaycast, previewRaycastCount), ToMilliseconds(previewRaycastMax), previewRaycastCount,
            AverageMs(previewUpdate, previewUpdateCount), ToMilliseconds(previewUpdateMax), previewUpdateCount);
    }

    private static void Record(double milliseconds, ref long total, ref long maximum, ref int count)
    {
        long ticks = ToStopwatchTicks(milliseconds);
        Interlocked.Add(ref total, ticks);
        Interlocked.Increment(ref count);
        AtomicMax(ref maximum, ticks);
    }

    private static long ToStopwatchTicks(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds <= 0) return 0;
        return (long)Math.Min(long.MaxValue, milliseconds * Stopwatch.Frequency / 1000.0);
    }

    private static double AverageMs(long ticks, int count) => count <= 0 ? 0 : ToMilliseconds(ticks) / count;
    private static double ToMilliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static void AtomicMax(ref int location, int value)
    {
        int current = Volatile.Read(ref location);
        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref location, value, current);
            if (observed == current) return;
            current = observed;
        }
    }

    private static void AtomicMax(ref long location, long value)
    {
        long current = Volatile.Read(ref location);
        while (value > current)
        {
            long observed = Interlocked.CompareExchange(ref location, value, current);
            if (observed == current) return;
            current = observed;
        }
    }
}
