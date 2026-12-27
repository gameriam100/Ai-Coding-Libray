using System;

namespace VoxelForge.Native;

internal static class CameraRules
{
    /// <summary>
    /// The up vector for a look direction (unit length). Close to straight up or down the
    /// heading takes over, on the side that keeps the picture upright: behind the player
    /// when looking up, ahead when looking down.
    /// </summary>
    public static (double X, double Y, double Z) StableUp(double lookY, double yaw)
    {
        if (Math.Abs(lookY) < 0.985) return (0, 1, 0);
        double side = lookY > 0 ? -1 : 1;
        return (-Math.Sin(yaw) * side, 0, -Math.Cos(yaw) * side);
    }
}
