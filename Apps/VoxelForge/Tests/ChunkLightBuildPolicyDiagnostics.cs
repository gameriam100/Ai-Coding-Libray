using System;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class ChunkLightBuildPolicyDiagnostics
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Chunk light build policy: " + message);
    }

    public static void RunAll()
    {
        Check(!ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            false, false, true, false, false, true),
            "Disabled sunlight shading must never allocate a skylight map.");

        Check(!ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            true, false, true, false, false, false),
            "An exposed full-cube chunk should use the full-sun default.");

        Check(ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            true, false, true, false, false, true),
            "Covered air in a full-cube chunk needs a skylight map.");

        Check(ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            true, false, true, false, true, false),
            "Partial custom shapes need a skylight map even if their column count looks solid.");

        Check(ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            true, false, false, true, false, false),
            "Detailed microvoxels keep their sunlight map.");

        Check(!ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            true, true, false, true, false, false),
            "A far-only microvoxel chunk without a roof can use full sun.");

        Check(ChunkLightBuildPolicy.ShouldBuildSunlightMap(
            true, true, false, true, false, true),
            "A roof above far-only microvoxels needs a skylight map.");
    }
}
