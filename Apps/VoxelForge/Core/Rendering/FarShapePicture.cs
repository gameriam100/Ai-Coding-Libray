namespace VoxelForge.Native;

/// <summary>
/// The top, bottom and side picture of a custom shape with several materials, used on
/// its far box so that it keeps its colours instead of turning into its main material.
/// </summary>
internal static class FarShapePicture
{
    /// <summary>Appended to a block id to name its picture's atlas entry.</summary>
    public const string IdSuffix = "#far";
    private const int Edge = 16, TileBytes = Edge * Edge * 4;

    /// <summary>
    /// Returns [top, bottom, side] tiles (BGRA, row 0 at v = 0), or null when the shape
    /// shows one material only. Gaps take the average colour of the picture.
    /// </summary>
    /// <param name="occupancy">16^3 voxels, x + 16 * (z + 16 * y).</param>
    /// <param name="voxelMaterials">Index into <paramref name="materials"/> per voxel.</param>
    /// <param name="materials">[top, bottom, side] tiles per material index.</param>
    /// <param name="own">The block's own tiles, for an index without a material.</param>
    public static byte[][]? Bake(bool[] occupancy, byte[] voxelMaterials,
        IReadOnlyList<byte[][]> materials, byte[][] own)
    {
        int first = -1;
        bool several = false;
        for (int i = 0; i < occupancy.Length && !several; i++)
        {
            if (!occupancy[i]) continue;
            if (first < 0) first = voxelMaterials[i];
            else several = voxelMaterials[i] != first;
        }
        if (!several) return null;

        var picture = new byte[3][];
        Span<long> sum = stackalloc long[4];
        for (int face = 0; face < 3; face++)
        {
            var tile = picture[face] = new byte[TileBytes];
            var filled = new bool[Edge * Edge];
            sum.Clear();
            int hits = 0;
            for (int v = 0; v < Edge; v++)
            for (int u = 0; u < Edge; u++)
            {
                int voxel = FirstSeen(occupancy, face, u, v);
                if (voxel < 0) continue;
                int material = voxelMaterials[voxel];
                byte[] source = (material < materials.Count ? materials[material] : own)[face];
                int at = (v * Edge + u) * 4;
                for (int c = 0; c < 4; c++) sum[c] += tile[at + c] = source[at + c];
                filled[v * Edge + u] = true;
                hits++;
            }
            if (hits == 0) return null;
            for (int p = 0; p < filled.Length; p++)
                if (!filled[p])
                    for (int c = 0; c < 4; c++) tile[p * 4 + c] = (byte)((sum[c] + hits / 2) / hits);
        }
        return picture;
    }

    // Face 0 looks down, 1 up, 2 along -Z and, past a gap, along -X; (u, v) as the
    // far mesher maps them.
    private static int FirstSeen(bool[] occupancy, int face, int u, int v)
    {
        for (int d = 0; d < Edge; d++)
        {
            int index = face switch
            {
                0 => u + Edge * (v + Edge * (Edge - 1 - d)),
                1 => u + Edge * (v + Edge * d),
                _ => u + Edge * (Edge - 1 - d + Edge * v)
            };
            if (occupancy[index]) return index;
        }
        if (face != 2) return -1;
        for (int d = 0; d < Edge; d++)
        {
            int index = Edge - 1 - d + Edge * (u + Edge * v);
            if (occupancy[index]) return index;
        }
        return -1;
    }
}
