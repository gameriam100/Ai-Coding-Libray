using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private readonly Demo7VoxelWorld _demo7World;
    private Demo7VoxelRenderer? _demo7RayRenderer;

    private void DrawDemo7World(RenderCameraState camera, int width, int height, double renderDistance)
    {
        _demo7RayRenderer ??= new Demo7VoxelRenderer(_demo7World);
        _demo7RayRenderer.Draw(camera, width, height, renderDistance);
        _lastChunkDrawCalls = 1;
        _lastTotalDrawCalls++;
        PublishChunkSubmissionMetrics(1, 1, 1);
    }
}
