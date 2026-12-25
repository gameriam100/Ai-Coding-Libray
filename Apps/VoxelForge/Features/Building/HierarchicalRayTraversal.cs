namespace VoxelForge.Native;

/// <summary>
/// Coordinate-only DDA math for skipping a canonical empty 64³, 8³, or 2³
/// hierarchy cell. Kept independent of WPF types so the production routine can
/// be exercised by the standalone picking diagnostics.
/// </summary>
internal static class HierarchicalRayTraversal
{
    /// <summary>
    /// A microvoxel hierarchy group is also empty in the combined voxel world
    /// only when no whole-block parent cell overlaps it. Parent cells include
    /// ordinary blocks and custom 16³ shapes, so any such cell conservatively
    /// prevents the microvoxel skip.
    /// </summary>
    public static bool IsWholeBlockParentGroupEmpty(
        HierarchicalVoxelWorldStore world,
        int microX, int microY, int microZ,
        int stepCells)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (stepCells is not (2 or 8 or 64))
            return false;

        int groupMinX = microX & ~(stepCells - 1);
        int groupMinY = microY & ~(stepCells - 1);
        int groupMinZ = microZ & ~(stepCells - 1);
        int groupMaxX = (int)Math.Min(int.MaxValue, (long)groupMinX + stepCells - 1L);
        int groupMaxY = (int)Math.Min(int.MaxValue, (long)groupMinY + stepCells - 1L);
        int groupMaxZ = (int)Math.Min(int.MaxValue, (long)groupMinZ + stepCells - 1L);

        // Arithmetic right-shift is floor division for signed power-of-two
        // coordinates, including groups that straddle negative block origins.
        return !world.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock,
            groupMinX >> 4, groupMinY >> 4, groupMinZ >> 4,
            groupMaxX >> 4, groupMaxY >> 4, groupMaxZ >> 4);
    }

    public static bool TrySkipEmptyCell(
        int stepCells,
        double originX, double originY, double originZ,
        double directionX, double directionY, double directionZ,
        ref int x, ref int y, ref int z,
        int stepX, int stepY, int stepZ,
        ref double maxX, ref double maxY, ref double maxZ,
        double exit, double traceReach,
        ref double currentT,
        out (int X, int Y, int Z) entryNormal)
    {
        entryNormal = (0, 0, 0);
        if (stepCells is not (2 or 8 or 64))
            return false;

        int groupX = x & ~(stepCells - 1);
        int groupY = y & ~(stepCells - 1);
        int groupZ = z & ~(stepCells - 1);
        double boundaryX = stepX > 0 ? groupX + stepCells
            : stepX < 0 ? groupX : double.NaN;
        double boundaryY = stepY > 0 ? groupY + stepCells
            : stepY < 0 ? groupY : double.NaN;
        double boundaryZ = stepZ > 0 ? groupZ + stepCells
            : stepZ < 0 ? groupZ : double.NaN;
        double tX = double.IsNaN(boundaryX) ? double.PositiveInfinity
            : (boundaryX - originX) / directionX;
        double tY = double.IsNaN(boundaryY) ? double.PositiveInfinity
            : (boundaryY - originY) / directionY;
        double tZ = double.IsNaN(boundaryZ) ? double.PositiveInfinity
            : (boundaryZ - originZ) / directionZ;
        double groupExit = Math.Min(tX, Math.Min(tY, tZ));
        if (!double.IsFinite(groupExit) ||
            groupExit <= currentT + 1e-10 ||
            groupExit > exit + 1e-7 ||
            groupExit > traceReach + 1e-7)
            return false;

        const double tieEpsilon = 1e-9;
        bool crossedX = Math.Abs(tX - groupExit) <= tieEpsilon;
        bool crossedY = Math.Abs(tY - groupExit) <= tieEpsilon;
        bool crossedZ = Math.Abs(tZ - groupExit) <= tieEpsilon;
        if (!crossedX && !crossedY && !crossedZ)
            return false;

        double advance = groupExit + 1e-7;
        x = (int)Math.Floor(originX + directionX * advance);
        y = (int)Math.Floor(originY + directionY * advance);
        z = (int)Math.Floor(originZ + directionZ * advance);
        maxX = stepX > 0 ? (x + 1 - originX) / directionX
            : stepX < 0 ? (x - originX) / directionX : double.PositiveInfinity;
        maxY = stepY > 0 ? (y + 1 - originY) / directionY
            : stepY < 0 ? (y - originY) / directionY : double.PositiveInfinity;
        maxZ = stepZ > 0 ? (z + 1 - originZ) / directionZ
            : stepZ < 0 ? (z - originZ) / directionZ : double.PositiveInfinity;

        (double normalX, double normalY, double normalZ) =
            BuildInteractionRules.ResolveRayBoundaryNormal(
                crossedX, crossedY, crossedZ, directionX, directionY, directionZ);
        entryNormal = (
            checked((int)normalX),
            checked((int)normalY),
            checked((int)normalZ));
        currentT = groupExit;
        return true;
    }
}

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
