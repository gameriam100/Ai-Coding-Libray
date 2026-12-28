using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Hosting;

public interface IEngineRenderSink
{
    void Resize(int width, int height);
    bool TryStageChunk(ChunkCoordinate chunk, RegionModelGeometry geometry);
    void CommitChunks(WorldRegionCoordinate region);
    void DiscardStagedChunks(WorldRegionCoordinate region);
    bool TryShowModel(WorldRegionCoordinate region, RegionModelGeometry geometry);
    void Release(WorldRegionCoordinate region);
}