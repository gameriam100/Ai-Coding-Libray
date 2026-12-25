namespace VoxelForge.Native;

/// <summary>
/// Regression coverage for the adaptive promotion of dense materialized page
/// sets to 64³ hierarchical GPU ray regions.
/// </summary>
internal static class HierarchicalMicroVoxelRayPayloadDiagnostics
{
    public static void RunAll()
    {
        DenseIrregularRegionUsesOneHierarchicalProxy();
        RepeatedPagesRemainDeduplicatedOnThe16CubePath();
        LightVariationKeepsThePerPagePath();
        OccludedParentPagesKeepThePerPagePath();
        Console.WriteLine("PASS: dense tiny-voxel pages promote to hierarchical 64³ ray regions only when texture size and lighting parity are preserved.");
    }

    private static void DenseIrregularRegionUsesOneHierarchicalProxy()
    {
        Dictionary<(int X, int Y, int Z), int[]> pages = CreateUniquePages();
        var builder = new RayVoxelChunkDataBuilder();

        HashSet<(int X, int Y, int Z)> consumed =
            HierarchicalMicroVoxelRayPayloadBuilder.AddMaterializedRegions(
                builder, pages, new byte[18 * 18 * 18],
                0, 0, 0, static (_, _, _) => 7);

        Require(consumed.Count == 64, "A full set of unique materialized pages should be consumed by one 64³ region.");
        RayVoxelChunkData data = builder.Build();
        Require(data.Instances.Length == 1 && data.Shapes.Length == 1,
            "A dense 4³ page group should submit one proxy and one texture shape.");
        Require(data.Shapes[0].Dimension == 64 && data.Shapes[0].IsHierarchical,
            "The dense proxy must use a 64³ hierarchy shape.");
        Require(data.Instances[0].X == 0 && data.Instances[0].Y == 0 && data.Instances[0].Z == 0,
            "The merged region must begin at its 4×4×4 parent-block origin.");
        Require(data.Instances[0].Flags == RayVoxelInstanceFlags.HierarchicalMicroVoxelRegion,
            "The merged region must select the 4-unit proxy scale.");
        Require(data.Instances[0].BlockLight == 7 && data.Instances[0].Palette == 0,
            "The merged region must preserve the common block light and material palette.");
        Require(data.Shapes[0].GetVoxel(0, 0, 0) == 1,
            "The first page's first material was not copied into the 64³ region.");
        Require(data.Shapes[0].GetVoxel(63, 48, 51) == 64,
            "The final page's material and XYZ page translation were not preserved.");
        Require(data.Shapes[0].IsCoarseCellOccupied(63, 48, 51) &&
            data.Shapes[0].IsFineCellOccupied(63, 48, 51),
            "The 2³ and 8³ occupancy summaries must include the final page's occupied voxel.");
        Require(data.UploadBytes == 15L + 64L * 64 * 64 + 8 + 512,
            "Merged payload accounting must include the fine and parent occupancy textures.");
    }

    private static void RepeatedPagesRemainDeduplicatedOnThe16CubePath()
    {
        var pages = new Dictionary<(int X, int Y, int Z), int[]>();
        for (int y = 0; y < 4; y++)
        for (int z = 0; z < 4; z++)
        for (int x = 0; x < 4; x++)
        {
            var page = new int[RayVoxelShape.VoxelCount];
            page[5 + 16 * (8 + 16 * 7)] = 1;
            pages.Add((x, y, z), page);
        }

        var builder = new RayVoxelChunkDataBuilder();
        HashSet<(int X, int Y, int Z)> consumed =
            HierarchicalMicroVoxelRayPayloadBuilder.AddMaterializedRegions(
                builder, pages, new byte[18 * 18 * 18],
                0, 0, 0, static (_, _, _) => 7);

        Require(consumed.Count == 0 && builder.Build().IsEmpty,
            "Repeated 16³ page templates must keep using their globally shared compact shape.");
    }

    private static void LightVariationKeepsThePerPagePath()
    {
        Dictionary<(int X, int Y, int Z), int[]> pages = CreateUniquePages();
        var builder = new RayVoxelChunkDataBuilder();
        HashSet<(int X, int Y, int Z)> consumed =
            HierarchicalMicroVoxelRayPayloadBuilder.AddMaterializedRegions(
                builder, pages, new byte[18 * 18 * 18],
                0, 0, 0, static (x, _, _) => (byte)(x & 1));

        Require(consumed.Count == 0 && builder.Build().IsEmpty,
            "A 64³ region with varying parent block light must retain per-page lighting.");
    }

    private static void OccludedParentPagesKeepThePerPagePath()
    {
        Dictionary<(int X, int Y, int Z), int[]> pages = CreateUniquePages();
        var occupancy = new byte[18 * 18 * 18];
        Array.Fill(occupancy, (byte)1);
        var builder = new RayVoxelChunkDataBuilder();
        HashSet<(int X, int Y, int Z)> consumed =
            HierarchicalMicroVoxelRayPayloadBuilder.AddMaterializedRegions(
                builder, pages, occupancy,
                0, 0, 0, static (_, _, _) => 7);

        Require(consumed.Count == 0 && builder.Build().IsEmpty,
            "A region containing parent-occluded pages must not be promoted as one proxy.");
    }

    private static Dictionary<(int X, int Y, int Z), int[]> CreateUniquePages()
    {
        var pages = new Dictionary<(int X, int Y, int Z), int[]>();
        int pattern = 0;
        for (int y = 0; y < 4; y++)
        for (int z = 0; z < 4; z++)
        for (int x = 0; x < 4; x++)
        {
            var page = new int[RayVoxelShape.VoxelCount];
            page[pattern] = pattern * 3 + 1;
            pages.Add((x, y, z), page);
            pattern++;
        }
        return pages;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
