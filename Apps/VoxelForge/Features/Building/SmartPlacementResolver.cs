using System;
using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

internal static class SmartPlacementResolver
{
    internal readonly record struct Result(
        int X, int Y, int Z,
        Vector3D FaceNormal,
        bool Snapped,
        bool Assisted);

    public static Result Resolve(
        int hitCellX,
        int hitCellY,
        int hitCellZ,
        Point3D hitPosition,
        Vector3D hitNormal,
        Vector3D rayDirection,
        double gridSize = 1.0,
        double snapRadius = 0.22,
        bool enabled = true,
        bool overrideAssist = false,
        bool isFloor = false,
        bool verticalBuildingAssist = true,
        double verticalIntentScore = 0.0)
    {
        gridSize = Math.Max(0.0001, Math.Abs(gridSize));
        if (isFloor)
            return new Result(hitCellX, hitCellY, hitCellZ, new Vector3D(0, 1, 0), true, false);

        Vector3D normal = hitNormal;
        if (normal.LengthSquared < 1e-10)
            normal = new Vector3D(0, 1, 0);
        else
            normal.Normalize();

        bool assisted = false;
        bool predictedTopFace = false;
        if ((enabled || verticalBuildingAssist) && !overrideAssist)
        {
            double topDistance = Math.Abs(hitPosition.Y - (hitCellY + 1) * gridSize);
            double bottomDistance = Math.Abs(hitPosition.Y - hitCellY * gridSize);
            double radius = Math.Clamp(snapRadius, 0.0, 0.49) * gridSize;

            // Camera angle predicts an upward build; recent cursor motion adjusts
            // the score, so moving upward reinforces top-face intent.
            if (verticalBuildingAssist && verticalIntentScore >= 0.50 && rayDirection.Y < 0.15 && normal.Y < 0.65)
            {
                normal = new Vector3D(0, 1, 0);
                predictedTopFace = true;
                assisted = true;
            }
            else if (verticalBuildingAssist && rayDirection.Y < -0.08 && topDistance <= radius && normal.Y < 0.5)
            {
                normal = new Vector3D(0, 1, 0);
                predictedTopFace = true;
                assisted = true;
            }
            else if (enabled && rayDirection.Y > 0.08 && bottomDistance <= radius && normal.Y > -0.5)
            {
                normal = new Vector3D(0, -1, 0);
                assisted = true;
            }
        }

        // Clamp the two coordinates that lie along the selected face into the
        // struck cell. This matters at exact edges: without it, a top-face hit at
        // x == cellX + 1 could incorrectly snap to the block beside the stack.
        double inset = gridSize * 1e-6;
        Point3D facePoint = hitPosition;
        if (predictedTopFace)
            facePoint.Y = (hitCellY + 1) * gridSize - inset;
        if (Math.Abs(normal.Y) > 0.5)
        {
            facePoint.X = Math.Clamp(facePoint.X, hitCellX * gridSize + inset, (hitCellX + 1) * gridSize - inset);
            facePoint.Z = Math.Clamp(facePoint.Z, hitCellZ * gridSize + inset, (hitCellZ + 1) * gridSize - inset);
        }
        else if (Math.Abs(normal.X) > 0.5)
        {
            facePoint.Y = Math.Clamp(facePoint.Y, hitCellY * gridSize + inset, (hitCellY + 1) * gridSize - inset);
            facePoint.Z = Math.Clamp(facePoint.Z, hitCellZ * gridSize + inset, (hitCellZ + 1) * gridSize - inset);
        }
        else
        {
            facePoint.X = Math.Clamp(facePoint.X, hitCellX * gridSize + inset, (hitCellX + 1) * gridSize - inset);
            facePoint.Y = Math.Clamp(facePoint.Y, hitCellY * gridSize + inset, (hitCellY + 1) * gridSize - inset);
        }

        // Offset half a grid cell along the selected face normal, then snap to the
        // nearest voxel cell. The editor always remains grid-aligned, including when
        // Alt temporarily disables the face-assist correction.
        Point3D offset = facePoint + normal * (gridSize * 0.5);
        int x = (int)Math.Floor(offset.X / gridSize + 1e-9);
        int y = (int)Math.Floor(offset.Y / gridSize + 1e-9);
        int z = (int)Math.Floor(offset.Z / gridSize + 1e-9);
        return new Result(x, y, z, normal, true, assisted);
    }
}
