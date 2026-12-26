namespace VoxelForge.Native;

[RegressionSuite]
internal static class VolumeGenerationMergeDiagnostics
{
    public static void RunAll()
    {
        var old = MicroVoxelRegionDescriptor.Uniform(new MicroVoxelRegionBounds(0, 0, 0, 31, 15, 15), 1);
        var source = new EditSource { Regions = [old], RegionCells = old.Bounds.CellCount };
        var added = MicroVoxelRegionDescriptor.Uniform(new MicroVoxelRegionBounds(32, 0, 0, 63, 15, 15), 2);

        EditStep? step = VolumeGenerationMerge.Compile(source, [added]);
        Check(step?.Regions is { Length: 2 } && step.Regions.Contains(old) && step.Regions.Contains(added),
            "added regions join the old ones");
        Check(step!.RegionCells == 2 * old.Bounds.CellCount, "the occupied count covers both");
        Check(step.Columns.Count == 0 && step.Pages.Count == 0 && step.Lights.Count == 0, "nothing else changes");

        var onRegion = MicroVoxelRegionDescriptor.Uniform(new MicroVoxelRegionBounds(31, 0, 0, 40, 3, 3), 2);
        Check(VolumeGenerationMerge.Compile(source, [onRegion]) is null, "an old region is not overwritten");

        var page = new MicroPageData();
        page.Set(0, 3);
        source.Pages[new Cell(3, 0, 0)] = page; // microvoxels 48..63
        Check(VolumeGenerationMerge.Compile(source, [added]) is null, "single small blocks are not overwritten");
        Check(VolumeGenerationMerge.Compile(new EditSource(), [])!.IsEmpty, "nothing generated, nothing changed");

        var occupancy = new ulong[MicroVoxelRegionStore.OccupancyWordCount];
        var materials = new ushort[MicroVoxelRegionStore.PageCellCount];
        occupancy[0] = 0b101;
        materials[0] = materials[2] = 7;
        MicroVoxelRegionDescriptor region = VolumeGenerationMerge.ToRegion(
            new VolumeGenerationPage(-1, 2, 0, occupancy, materials, 2));
        Check(region.Bounds == new MicroVoxelRegionBounds(-16, 32, 0, -1, 47, 15), "page position");
        Check(region.TryGetMaterial(-14, 32, 0, out ushort material) && material == 7 &&
            !region.TryGetMaterial(-15, 32, 0, out _), "page contents");

        VolumeGenerationEstimate Pages(long count) => new(0, 0, count, count, 0, 0, 0, 0, 0);
        long reserve = VolumeGenerationPreflight.MemoryReserveBytes, each = VolumeGenerationPreflight.BytesPerRegion;
        Check(VolumeGenerationPreflight.FitsMemory(Pages(100), VolumeGenerationPattern.HollowShell, reserve + 100 * each) &&
            !VolumeGenerationPreflight.FitsMemory(Pages(101), VolumeGenerationPattern.HollowShell, reserve + 100 * each),
            "page patterns need memory per page");
        Check(VolumeGenerationPreflight.FitsMemory(Pages(1_000_000), VolumeGenerationPattern.Solid, reserve + each),
            "a solid volume is one region");
        Check(!VolumeGenerationPreflight.FitsMemory(Pages(1), VolumeGenerationPattern.Solid, reserve),
            "the reserve stays free");
        Check(VolumeGenerationPreflight.FitsMemory(Pages(100_000), VolumeGenerationPattern.ProceduralMask, long.MaxValue),
            "unknown free memory does not refuse");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }
}
