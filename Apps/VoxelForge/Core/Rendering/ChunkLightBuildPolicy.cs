namespace VoxelForge.Native;

/// <summary>
/// Decides when a chunk needs a CPU skylight flood. Open full-cube chunks use the
/// default full-sun texture; covered block air, partial shapes, and detailed microvoxels
/// keep the per-chunk skylight map.
/// </summary>
internal static class ChunkLightBuildPolicy
{
    public static bool ShouldBuildSunlightMap(
        bool shadingEnabled,
        bool farOnly,
        bool hasBlockCells,
        bool hasLooseVoxels,
        bool hasPartialCustomShapes,
        bool hasShadedCells)
    {
        if (!shadingEnabled || (!hasBlockCells && !hasLooseVoxels))
            return false;

        if (hasPartialCustomShapes || hasShadedCells)
            return true;

        // Detailed meshes still shade loose voxels locally. Far-only meshes can skip
        // the map unless a roof above them makes sunlight differ from open sky.
        return hasLooseVoxels && !farOnly;
    }
}
