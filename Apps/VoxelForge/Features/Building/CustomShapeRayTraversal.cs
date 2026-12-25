namespace VoxelForge.Native;

/// <summary>
/// Coordinate-only traversal of a custom block's fine 16³ occupancy. This is
/// shared by the editor picker and standalone diagnostics so custom cut-outs,
/// negative parent coordinates, and placement-face normals use the same path.
/// </summary>
internal static class CustomShapeRayTraversal
{
    public static bool TryHitOccupiedVoxel(
        bool[] occupancy,
        int blockX, int blockY, int blockZ,
        double originX, double originY, double originZ,
        double directionX, double directionY, double directionZ,
        double segmentEnter, double segmentExit,
        double entryNormalX, double entryNormalY, double entryNormalZ,
        out double hitTime,
        out (double X, double Y, double Z) hitNormal)
    {
        hitTime = 0;
        hitNormal = (0, 0, 0);
        if (occupancy is null || occupancy.Length != RayVoxelShape.VoxelCount)
            return false;

        const double startEpsilon = 1e-7;
        double startT = segmentEnter + startEpsilon;
        double startX = originX + directionX * startT;
        double startY = originY + directionY * startT;
        double startZ = originZ + directionZ * startT;
        int x = Math.Clamp((int)Math.Floor((startX - blockX) * 16.0), 0, 15);
        int y = Math.Clamp((int)Math.Floor((startY - blockY) * 16.0), 0, 15);
        int z = Math.Clamp((int)Math.Floor((startZ - blockZ) * 16.0), 0, 15);
        int stepX = Math.Sign(directionX);
        int stepY = Math.Sign(directionY);
        int stepZ = Math.Sign(directionZ);
        double deltaX = stepX == 0 ? double.PositiveInfinity : Math.Abs(1.0 / (directionX * 16.0));
        double deltaY = stepY == 0 ? double.PositiveInfinity : Math.Abs(1.0 / (directionY * 16.0));
        double deltaZ = stepZ == 0 ? double.PositiveInfinity : Math.Abs(1.0 / (directionZ * 16.0));
        double maxX = stepX > 0
            ? (blockX + (x + 1) / 16.0 - originX) / directionX
            : stepX < 0
                ? (blockX + x / 16.0 - originX) / directionX
                : double.PositiveInfinity;
        double maxY = stepY > 0
            ? (blockY + (y + 1) / 16.0 - originY) / directionY
            : stepY < 0
                ? (blockY + y / 16.0 - originY) / directionY
                : double.PositiveInfinity;
        double maxZ = stepZ > 0
            ? (blockZ + (z + 1) / 16.0 - originZ) / directionZ
            : stepZ < 0
                ? (blockZ + z / 16.0 - originZ) / directionZ
                : double.PositiveInfinity;

        double currentT = segmentEnter;
        (double X, double Y, double Z) normal =
            (entryNormalX, entryNormalY, entryNormalZ);
        for (int step = 0; step < 48; step++)
        {
            if ((uint)x >= 16 || (uint)y >= 16 || (uint)z >= 16 ||
                currentT > segmentExit + 1e-7)
                break;

            int index = x + 16 * (z + 16 * y);
            if (occupancy[index])
            {
                if (normal.X * normal.X + normal.Y * normal.Y + normal.Z * normal.Z < 1e-8)
                {
                    if (Math.Abs(directionY) >= Math.Abs(directionX) &&
                        Math.Abs(directionY) >= Math.Abs(directionZ))
                        normal = (0, -Math.Sign(directionY), 0);
                    else if (Math.Abs(directionX) >= Math.Abs(directionZ))
                        normal = (-Math.Sign(directionX), 0, 0);
                    else
                        normal = (0, 0, -Math.Sign(directionZ));
                }

                hitTime = currentT;
                hitNormal = normal;
                return true;
            }

            double nextT = Math.Min(maxX, Math.Min(maxY, maxZ));
            if (!double.IsFinite(nextT) || nextT >= segmentExit - 1e-9)
                break;

            const double tieEpsilon = 1e-9;
            bool crossedX = Math.Abs(maxX - nextT) <= tieEpsilon;
            bool crossedY = Math.Abs(maxY - nextT) <= tieEpsilon;
            bool crossedZ = Math.Abs(maxZ - nextT) <= tieEpsilon;
            if (!crossedX && !crossedY && !crossedZ)
                break;

            if (crossedX) { x += stepX; maxX += deltaX; }
            if (crossedY) { y += stepY; maxY += deltaY; }
            if (crossedZ) { z += stepZ; maxZ += deltaZ; }
            normal = BuildInteractionRules.ResolveRayBoundaryNormal(
                crossedX, crossedY, crossedZ, directionX, directionY, directionZ);
            currentT = nextT;
        }

        return false;
    }
}
