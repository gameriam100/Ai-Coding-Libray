namespace VoxelForge.Native;

// Shared switch for CPU chunk payload construction and GPU submission. Keep
// indexed mesh shader compilation off while all active voxel surfaces use DDA.
internal static class VoxelRenderingMode
{
    public const bool UseUnifiedHierarchicalRayVoxelRendering = true;
}
