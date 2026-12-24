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

    public static bool ShouldUseDrawingPlanePreview(
        bool drawingMode, bool smallBlocksMode, bool drawingPlaneActive) =>
        drawingMode && !smallBlocksMode && drawingPlaneActive;

    public static bool TryResolveDrawingCell(
        double originX, double originY, double originZ,
        double directionX, double directionY, double directionZ,
        string? axis, double planeCoordinate,
        out (int X, int Y, int Z) cell)
    {
        cell = default;
        if (axis is not ("x" or "y" or "z") || !double.IsFinite(planeCoordinate))
            return false;

        double planeOrigin = axis switch
        {
            "x" => originX,
            "y" => originY,
            _ => originZ
        };
        double planeDirection = axis switch
        {
            "x" => directionX,
            "y" => directionY,
            _ => directionZ
        };
        if (!double.IsFinite(planeOrigin) || !double.IsFinite(planeDirection) ||
            Math.Abs(planeDirection) < 1e-7)
            return false;

        double distance = (planeCoordinate - planeOrigin) / planeDirection;
        if (!double.IsFinite(distance) || distance <= 0)
            return false;

        double hitX = originX + directionX * distance;
        double hitY = originY + directionY * distance;
        double hitZ = originZ + directionZ * distance;
        if (axis == "x") hitX = planeCoordinate;
        else if (axis == "y") hitY = planeCoordinate;
        else hitZ = planeCoordinate;

        if (!TryFloorToInt(hitX, out int x) ||
            !TryFloorToInt(hitY, out int y) ||
            !TryFloorToInt(hitZ, out int z))
            return false;

        cell = (x, y, z);
        return true;
    }

    private static bool TryFloorToInt(double value, out int coordinate)
    {
        double floored = Math.Floor(value);
        if (!double.IsFinite(floored) || floored < int.MinValue || floored > int.MaxValue)
        {
            coordinate = 0;
            return false;
        }

        coordinate = (int)floored;
        return true;
    }
}
