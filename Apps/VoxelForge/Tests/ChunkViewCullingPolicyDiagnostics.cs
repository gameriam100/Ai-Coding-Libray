namespace VoxelForge.Native;

internal static class ChunkViewCullingPolicyDiagnostics
{
    public static void RunAll()
    {
        VerifyRenderDistanceIsIndependent();
        VerifyPerspectiveFrustumIsIndependent();
        VerifyOrthographicFrustumAndNearFarPlanes();
    }

    private static void VerifyRenderDistanceIsIndependent()
    {
        Check(ChunkViewCullingPolicy.IntersectsRenderDistance(9, 0, 0, 10, 10, 1),
            "A chunk sphere overlapping the horizontal render limit should remain.");
        Check(!ChunkViewCullingPolicy.IntersectsRenderDistance(12, 0, 0, 10, 10, 1),
            "A chunk beyond the horizontal render limit should be rejected independently.");
        Check(!ChunkViewCullingPolicy.IntersectsRenderDistance(0, 12, 0, 10, 10, 1),
            "Vertical render distance must be enforced independently.");
    }

    private static void VerifyPerspectiveFrustumIsIndependent()
    {
        Check(ChunkViewCullingPolicy.IntersectsViewFrustum(
                10, 0, 0, false, 0, 0, 1, 1, 1.4142f, 1.4142f, 0.1f, 100, 0.5f),
            "A centered perspective sphere inside the near/far planes should remain.");
        Check(!ChunkViewCullingPolicy.IntersectsViewFrustum(
                -10, 0, 0, false, 0, 0, 1, 1, 1.4142f, 1.4142f, 0.1f, 100, 0.5f),
            "A sphere behind the camera must be rejected even when it is inside render distance.");
        Check(!ChunkViewCullingPolicy.IntersectsViewFrustum(
                10, 20, 0, false, 0, 0, 0.5f, 0.5f, 1.118f, 1.118f, 0.1f, 100, 0.5f),
            "A sphere outside the view cone must be rejected independently of render distance.");
    }

    private static void VerifyOrthographicFrustumAndNearFarPlanes()
    {
        Check(ChunkViewCullingPolicy.IntersectsViewFrustum(
                10, 4, 2, true, 5, 3, 0, 0, 1, 1, 0.1f, 100, 0.5f),
            "A sphere intersecting an orthographic view rectangle should remain.");
        Check(!ChunkViewCullingPolicy.IntersectsViewFrustum(
                10, 8, 0, true, 5, 3, 0, 0, 1, 1, 0.1f, 100, 0.5f),
            "A sphere outside an orthographic view rectangle should be rejected.");
        Check(!ChunkViewCullingPolicy.IntersectsViewFrustum(
                101, 0, 0, true, 5, 3, 0, 0, 1, 1, 0.1f, 100, 0.5f),
            "The far plane must remain an independent view-frustum limit.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
