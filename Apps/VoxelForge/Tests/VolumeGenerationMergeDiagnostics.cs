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

        // A player in blocks 0..0, 4..5: a shell around them is fine, a filled block is not.
        PlayerVolume player = PlayerVolume.At(0.5, 5.6, 0.5, 0.6, 1.8, 1.6);
        Check(player.MicroBounds() == new MicroVoxelRegionBounds(3, 64, 3, 12, 92, 12), $"player microvoxels, got {player.MicroBounds()}");
        MicroVoxelRegionDescriptor Box(int minX, int minY, int minZ, int maxX, int maxY, int maxZ) =>
            MicroVoxelRegionDescriptor.Uniform(new MicroVoxelRegionBounds(minX, minY, minZ, maxX, maxY, maxZ), 1);
        Check(!VolumeGenerationMerge.Buries([Box(-32, 48, -32, 2, 127, 47), Box(13, 48, -32, 47, 127, 47),
            Box(-32, 48, -32, 47, 63, 47), Box(-32, 93, -32, 47, 127, 47)], player), "walls around the player");
        Check(VolumeGenerationMerge.Buries([Box(12, 92, 12, 20, 100, 20)], player), "one microvoxel in the player");
        // The pattern's own cells count, not its box.
        var corner = new ulong[MicroVoxelRegionStore.OccupancyWordCount];
        corner[0] = 1;
        Check(!VolumeGenerationMerge.Buries([MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(0, 64, 0, 15, 95, 15), 0, 64, 0, corner, materials)], player), "an empty spot of a pattern");

        var maker = new EditWorld(16, 15, Lowest: 0);
        Check(maker.ContainsMicro(0, 0, 0, 255, 255, 255) && !maker.ContainsMicro(0, 16, 0, 511, 47, 511) &&
            !maker.ContainsMicro(-1, 0, 0, 1, 1, 1) && !maker.ContainsMicro(0, 0, 0, 1, 256, 1), "the maker room");
        var open = new EditWorld(256, 1000);
        Check(open.ContainsMicro(-16000, 0, -16000, 16015, 4095, 16015) && !open.ContainsMicro(0, -1, 0, 1, 1, 1) &&
            !open.ContainsMicro(0, 0, 0, 16016, 1, 1), "the world's edge");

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
