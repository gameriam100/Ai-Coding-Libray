using System.Numerics;
using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Hosting;

internal sealed class EngineContext : IAsyncDisposable
{
    internal EngineContext(VoxelWorldStore world, IEngineRenderSink sink, EngineSettings settings)
    {
        World = world;
        Sink = sink;
        Settings = settings;
        Representations = new RegionRepresentationManager(settings.Policy);
        Chunks = new ChunkMaterializationCoordinator(world);
        Models = new RegionModelBuildCoordinator(world);
        Preparation = new RegionChunkPreparationService(world, Representations, Chunks, Budget);
    }

    internal VoxelWorldStore World { get; }
    internal IEngineRenderSink Sink { get; }
    internal EngineSettings Settings { get; }
    internal RenderDistanceBudgetController Budget { get; } = new();
    internal RegionRepresentationManager Representations { get; }
    internal ChunkMaterializationCoordinator Chunks { get; }
    internal RegionModelBuildCoordinator Models { get; }
    internal RegionChunkPreparationService Preparation { get; }
    internal Vector3 Viewer { get; set; }
    internal long UploadedBytes { get; set; }
    internal string LastFailure { get; set; } = string.Empty;

    internal static float Distance(Vector3 point, Vector3 minimum, float edge) =>
        Vector3.Distance(point, Vector3.Clamp(point, minimum, minimum + new Vector3(edge)));

    internal float DistanceToRegion(WorldRegionCoordinate region)
    {
        const float edge = WorldRegionCoordinate.ChunksPerEdge * WorldCoordinates.ChunkEdge;
        return Distance(Viewer, new Vector3(region.X, region.Y, region.Z) * edge, edge);
    }

    public async ValueTask DisposeAsync()
    {
        await Chunks.DisposeAsync().ConfigureAwait(false);
        await Models.DisposeAsync().ConfigureAwait(false);
    }
}