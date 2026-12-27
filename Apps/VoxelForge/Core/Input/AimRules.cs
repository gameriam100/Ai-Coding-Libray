using System;

namespace VoxelForge.Native;

/// <summary>Keeps the aim from flickering on the seam between two cells.</summary>
internal static class AimRules
{
    /// <summary>How far past a cell's border the aim must be before the next cell takes over, in cells.</summary>
    public const double SeamMargin = 0.04;

    /// <summary>
    /// True while the ray still ends on the face aimed at before, widened by the margin.
    /// The face is the square of side <paramref name="size"/> at <paramref name="plane"/> on
    /// <paramref name="axis"/>, looking along <paramref name="sign"/>; <paramref name="u"/> and
    /// <paramref name="v"/> are its lowest corner on the two following axes. Anything the ray
    /// hits clearly before that plane (<paramref name="newDistance"/>) takes over at once.
    /// The direction must have length one.
    /// </summary>
    public static bool KeepsFace(
        double originX, double originY, double originZ,
        double directionX, double directionY, double directionZ,
        int axis, int sign, double plane, double u, double v, double size,
        double newDistance, double reach, out double t)
    {
        Span<double> origin = [originX, originY, originZ];
        Span<double> direction = [directionX, directionY, directionZ];
        t = 0;
        if (direction[axis] * sign >= -1e-9) return false;
        t = (plane - origin[axis]) / direction[axis];
        double margin = SeamMargin * size;
        if (t <= 0 || t > reach || newDistance < t - 2 * margin) return false;
        double pu = origin[(axis + 1) % 3] + direction[(axis + 1) % 3] * t;
        double pv = origin[(axis + 2) % 3] + direction[(axis + 2) % 3] * t;
        return pu >= u - margin && pu <= u + size + margin && pv >= v - margin && pv <= v + size + margin;
    }
}
