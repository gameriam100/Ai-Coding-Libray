using System.Diagnostics;
using System.Numerics;
using VoxelForge.Engine.Hosting;
using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Native;

internal static class NewEngineHostingDiagnostics
{
    private sealed class Sink : IEngineRenderSink
    {
        public HashSet<ChunkCoordinate> Staged { get; } = [];
        public HashSet<WorldRegionCoordinate> Chunked { get; } = [];
        public HashSet<WorldRegionCoordinate> Modelled { get; } = [];
        public void Resize(int width, int height) { }
        public bool TryStageChunk(ChunkCoordinate chunk, RegionModelGeometry geometry) { Staged.Add(chunk); return true; }
        public void CommitChunks(WorldRegionCoordinate region) { Modelled.Remove(region); Chunked.Add(region); }
        public void DiscardStagedChunks(WorldRegionCoordinate region) { }
        public bool TryShowModel(WorldRegionCoordinate region, RegionModelGeometry geometry) { Chunked.Remove(region); Modelled.Add(region); return true; }
        public void Release(WorldRegionCoordinate region) { Chunked.Remove(region); Modelled.Remove(region); }
    }

    public static void RunAll() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        var world = new VoxelWorldStore();
        world.SetVoxel(2, 0, 2, 1);
        var sink = new Sink();
        await using var engine = new VoxelEngine(world, sink, new EngineSettings(4, 3));
        var region = new WorldRegionCoordinate(0, 0, 0);
        VoxelCellEdit[] place = [new(2, 1, 2, VoxelCell.Solid(2))];
        engine.Start();
        engine.SetViewer(new Vector3(2.5f, 2.5f, 2.5f));
        Check(!engine.TryEdit(place).Accepted, "An unprepared region accepted an edit.");
        Check(engine.IsBlocked(2, 5, 2), "An unprepared region allowed movement.");

        Until(engine, () => engine.GetState(region) == RegionRepresentationState.EditableChunks, "Region never became editable.");
        Check(sink.Chunked.Contains(region) && !sink.Modelled.Contains(region), "Region has two or no visual owners.");
        Check(engine.IsBlocked(2, 0, 2) && !engine.IsBlocked(2, 5, 2), "Collision does not match blocks.");
        Check(engine.TryEdit(place).Accepted, "A nearby edit was refused.");
        Check(!engine.TryEdit([new(12, 1, 2, VoxelCell.Solid(2))]).Accepted, "An edit beyond four blocks was accepted.");
        Until(engine, () => engine.IsBlocked(2, 1, 2), "Edited chunk was not remeshed.");
        Check(engine.Undo().Accepted && world.GetVoxel(2, 1, 2) == 0, "Undo failed.");
        Check(engine.Redo().Accepted && world.GetVoxel(2, 1, 2) == 2, "Redo failed.");

        engine.SetViewer(new Vector3(100f, 2.5f, 2.5f));
        Until(engine, () => engine.GetState(region) == RegionRepresentationState.ModelOnly && sink.Modelled.Contains(region),
            "Region did not return to a model.");
        Check(!sink.Chunked.Contains(region) && world.GetVoxel(2, 1, 2) == 2, "Return to model lost ownership or an edit.");
        engine.Stop();
        Check(sink.Modelled.Count == 0 && sink.Chunked.Count == 0, "Stop left render resources.");
    }

    private static void Until(VoxelEngine engine, Func<bool> done, string message)
    {
        const long mb = 1024 * 1024;
        var telemetry = new RenderResourceTelemetry(1024 * mb, 0, 0, 2048 * mb, 0, mb, mb, mb, mb, 8 * mb, 0, 8, 16);
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Check(clock.Elapsed < TimeSpan.FromSeconds(60), message + " " + engine.GetDiagnostics().LastFailure);
            engine.Tick(telemetry, TimeSpan.FromMilliseconds(100));
            Thread.Sleep(1);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}