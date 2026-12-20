using System.Numerics;

namespace VoxelForge.Native;

/// <summary>
/// Validates the winding convention used by indexed voxel faces.
/// OpenGL treats counter-clockwise triangles as front-facing by default.
/// </summary>
internal static class VoxelFaceWinding
{
    public static bool IsCounterClockwise(Vector3 first, Vector3 second, Vector3 third, Vector3 outwardNormal)
    {
        Vector3 cross = Vector3.Cross(second - first, third - first);
        return Vector3.Dot(cross, outwardNormal) > 0f;
    }
}

internal static class VoxelFaceWindingDiagnostics
{
    public static void RunAll()
    {
        Vector3[][] faces =
        [
            [new(0,1,0), new(0,1,1), new(2,1,1), new(0,1,0)],
            [new(0,0,1), new(0,0,0), new(2,0,0), new(0,0,1)],
            [new(1,0,0), new(1,2,0), new(1,2,3), new(1,0,0)],
            [new(1,0,3), new(1,2,3), new(1,2,0), new(1,0,3)],
            [new(0,0,1), new(2,0,1), new(2,3,1), new(0,0,1)],
            [new(2,0,0), new(0,0,0), new(0,3,0), new(2,0,0)]
        ];
        Vector3[] normals =
        [
            Vector3.UnitY, -Vector3.UnitY, Vector3.UnitX,
            -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ
        ];

        for (int face = 0; face < faces.Length; face++)
        {
            Vector3[] corners = faces[face];
            if (!VoxelFaceWinding.IsCounterClockwise(corners[0], corners[1], corners[2], normals[face]))
                throw new InvalidOperationException($"Voxel face {face} is not counter-clockwise when viewed from outside.");
            if (VoxelFaceWinding.IsCounterClockwise(corners[0], corners[2], corners[1], normals[face]))
                throw new InvalidOperationException($"Voxel face {face} incorrectly accepts reversed winding.");
        }
    }
}
