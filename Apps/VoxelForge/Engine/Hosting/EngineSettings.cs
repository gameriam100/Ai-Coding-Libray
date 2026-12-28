using VoxelForge.Engine.Streaming;

namespace VoxelForge.Engine.Hosting;

public sealed record EngineSettings(
    int HorizontalRadiusChunks = 12,
    int VerticalRadiusChunks = 4,
    int MaximumMeshJobs = 2)
{
    public const int MinimumRadiusChunks = 3;

    public RepresentationPolicy Policy { get; init; } = RepresentationPolicy.Default;

    public void Validate()
    {
        if (HorizontalRadiusChunks is < MinimumRadiusChunks or > 64)
            throw new ArgumentOutOfRangeException(nameof(HorizontalRadiusChunks));
        if (VerticalRadiusChunks is < MinimumRadiusChunks or > 32)
            throw new ArgumentOutOfRangeException(nameof(VerticalRadiusChunks));
        if (MaximumMeshJobs is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(MaximumMeshJobs));
    }
}