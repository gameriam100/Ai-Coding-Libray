namespace VoxelForge.Native;

internal static class ChunkViewCullingPolicy
{
    public static bool IntersectsRenderDistance(
        float deltaX, float deltaY, float deltaZ,
        float horizontalLimit, float verticalLimit, float radius)
    {
        float horizontalWithRadius = horizontalLimit + radius;
        return deltaX * deltaX + deltaZ * deltaZ <= horizontalWithRadius * horizontalWithRadius &&
               MathF.Abs(deltaY) <= verticalLimit + radius;
    }

    public static bool IntersectsViewFrustum(
        float depth, float horizontal, float vertical,
        bool orthographic,
        float halfWidth, float halfHeight,
        float horizontalTan, float verticalTan,
        float horizontalPlaneRadiusScale, float verticalPlaneRadiusScale,
        float nearPlane, float farPlane, float radius)
    {
        if (depth + radius < nearPlane || depth - radius > farPlane)
            return false;

        if (orthographic)
            return horizontal <= halfWidth + radius &&
                   vertical <= halfHeight + radius;

        return horizontal - depth * horizontalTan <= radius * horizontalPlaneRadiusScale &&
               vertical - depth * verticalTan <= radius * verticalPlaneRadiusScale;
    }
}
