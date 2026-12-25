namespace VoxelForge.Native;

internal static class BuildInteractionRules
{
    public static (int X, int Y, int Z) ResolveAdjacentCell(
        int cellX, int cellY, int cellZ,
        double normalX, double normalY, double normalZ,
        bool isFloor)
    {
        if (isFloor)
            return (cellX, cellY, cellZ);

        // Preserve the editor's deterministic dominant-face tie-break:
        // X wins X ties, then Y wins Y/Z ties, otherwise use Z.
        if (Math.Abs(normalX) >= Math.Abs(normalY) &&
            Math.Abs(normalX) >= Math.Abs(normalZ))
            return (cellX + (normalX >= 0 ? 1 : -1), cellY, cellZ);
        if (Math.Abs(normalY) >= Math.Abs(normalX) &&
            Math.Abs(normalY) >= Math.Abs(normalZ))
            return (cellX, cellY + (normalY >= 0 ? 1 : -1), cellZ);
        return (cellX, cellY, cellZ + (normalZ >= 0 ? 1 : -1));
    }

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

    public static bool ShouldReuseConnectedPreviewRequest(
        long pendingRevision, long currentRevision,
        string? pendingSourceId, string currentSourceId) =>
        pendingRevision == currentRevision &&
        string.Equals(pendingSourceId, currentSourceId, StringComparison.Ordinal);

    public static bool TryResolveDrawingPlane(
        string? plane,
        int cellX, int cellY, int cellZ,
        double normalX, double normalY, double normalZ,
        double rayDirectionX, double rayDirectionZ,
        out string axis, out double planeCoordinate)
    {
        axis = string.Empty;
        planeCoordinate = 0;
        if (plane == "Floor")
        {
            axis = "y";
            planeCoordinate = (double)cellY + 1.0;
            return true;
        }
        if (plane != "Wall") return false;

        double horizontalX = normalX;
        double horizontalZ = normalZ;
        if (Math.Abs(horizontalX) + Math.Abs(horizontalZ) < 1e-8)
        {
            horizontalX = -rayDirectionX;
            horizontalZ = -rayDirectionZ;
        }
        if (Math.Abs(horizontalX) + Math.Abs(horizontalZ) < 1e-8)
            horizontalX = 1.0;

        bool useX = Math.Abs(horizontalX) >= Math.Abs(horizontalZ);
        double faceDirection = useX ? horizontalX : horizontalZ;
        int supportCoordinate = useX ? cellX : cellZ;
        axis = useX ? "x" : "z";
        planeCoordinate = faceDirection >= 0
            ? (double)supportCoordinate + 1.0
            : Math.BitDecrement((double)supportCoordinate);
        return true;
    }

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
