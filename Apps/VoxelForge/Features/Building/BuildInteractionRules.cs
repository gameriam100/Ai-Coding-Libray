namespace VoxelForge.Native;

internal static class BuildInteractionRules
{
    public static bool ShouldUseConnectedBlockAction(
        bool connectedBlocksEnabled, bool isFloor, bool hasVoxel)
    {
        // Connected Blocks is a dedicated full-size editing mode, so the legacy
        // small-block preference must not suppress its group actions.
        return connectedBlocksEnabled && !isFloor && hasVoxel;
    }

    public static (double X, double Y, double Z) ResolveRayBoundaryNormal(
        bool crossedX, bool crossedY, bool crossedZ,
        double directionX, double directionY, double directionZ)
    {
        double x = Math.Abs(directionX);
        double y = Math.Abs(directionY);
        double z = Math.Abs(directionZ);
        if (crossedX && (!crossedY || x >= y) && (!crossedZ || x >= z))
            return (-Math.Sign(directionX), 0, 0);
        if (crossedY && (!crossedZ || y >= z))
            return (0, -Math.Sign(directionY), 0);
        if (crossedZ)
            return (0, 0, -Math.Sign(directionZ));
        return (0, 0, 0);
    }
}
