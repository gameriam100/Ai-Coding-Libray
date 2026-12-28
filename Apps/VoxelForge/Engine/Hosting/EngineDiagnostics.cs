using VoxelForge.Engine.Streaming;

namespace VoxelForge.Engine.Hosting;

public sealed record EngineDiagnostics(
    IReadOnlyDictionary<RegionRepresentationState, int> RegionStates,
    int ModelTiles,
    int ChunkMeshes,
    int ResidentChunks,
    long ResidentChunkBytes,
    int QueuedModelJobs,
    int QueuedChunkJobs,
    int ActiveMeshJobs,
    long StaleJobs,
    long FailedJobs,
    long StagedUploadBytes,
    IReadOnlyDictionary<string, long> EditRefusals,
    string LastFailure);