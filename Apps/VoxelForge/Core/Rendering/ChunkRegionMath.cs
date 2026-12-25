namespace VoxelForge.Native;

/// <summary>
/// Maps signed chunk coordinates to their parent two-chunk graphics region
/// using mathematical floor division, including int.MinValue.
/// </summary>
internal static class ChunkRegionMath
{
    public static int FloorDivTwo(int value)
    {
        int quotient = value / 2;
        return value < 0 && (value & 1) != 0 ? quotient - 1 : quotient;
    }
}
