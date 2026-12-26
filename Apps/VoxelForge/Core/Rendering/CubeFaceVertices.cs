namespace VoxelForge.Native;

/// <summary>
/// Packs axis-aligned face rectangles with the winding and UV orientation of the
/// chunk meshers. Lighting is neutral: it comes from the chunk light volume.
/// </summary>
internal static class CubeFaceVertices
{
    private static readonly (int U, int V)[][] Corners =
    [
        [(0, 0), (0, 1), (1, 1), (1, 0)], [(0, 1), (0, 0), (1, 0), (1, 1)],
        [(0, 0), (0, 1), (1, 1), (1, 0)], [(1, 0), (1, 1), (0, 1), (0, 0)],
        [(0, 0), (1, 0), (1, 1), (0, 1)], [(1, 0), (0, 0), (0, 1), (1, 1)]
    ];

    public static int FaceLayer(int layerBase, int face) => layerBase + (face switch { 0 => 0, 1 => 1, _ => 2 });

    /// <summary>Appends greedy quads whose material is the block's layer base + 1.</summary>
    public static void Append(List<PackedVoxelVertex> output, IReadOnlyList<GreedyMeshQuad> quads,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ)
    {
        output.EnsureCapacity(checked(output.Count + quads.Count * 4));
        for (int i = 0; i < quads.Count; i++)
        {
            GreedyMeshQuad q = quads[i];
            Add(output, q.Face, q.Plane, q.U, q.V, q.Width, q.Height, FaceLayer(q.Material - 1, q.Face),
                0f, 0f, regionOffsetX, regionOffsetY, regionOffsetZ);
        }
    }

    /// <summary>
    /// Adds one quad in block units; (u, v) follow <see cref="GreedyMeshQuad"/>.
    /// Texture coordinates start at (uvU, uvV) and advance one per block, or back with a
    /// step of -1 (mirrored).
    /// </summary>
    public static void Add(List<PackedVoxelVertex> output, int face, float plane, float u, float v,
        float width, float height, int layer, float uvU, float uvV, float offsetX, float offsetY, float offsetZ,
        bool inner = false, float uvStepU = 1f, float uvStepV = 1f)
    {
        float normal = face % 2 == 0 ? 1f : -1f;
        foreach ((int du, int dv) in Corners[face])
        {
            float cu = u + du * width, cv = v + dv * height;
            (float x, float y, float z) = face switch
            {
                0 or 1 => (cu, plane, cv), 2 or 3 => (plane, cv, cu), _ => (cu, cv, plane)
            };
            output.Add(PackedVoxelVertexBuilder.PackVertex(x + offsetX, y + offsetY, z + offsetZ,
                face is 2 or 3 ? normal : 0, face is 0 or 1 ? normal : 0, face is 4 or 5 ? normal : 0,
                uvU + du * width * uvStepU, uvV + dv * height * uvStepV, layer, 1f, 1f, 0, 0, 0, inner: inner));
        }
    }
}
