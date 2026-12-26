namespace VoxelForge.Native;

/// <summary>
/// Turns well filled 16x16x16 pages of single microvoxels into pattern regions, which
/// save and load in any number. The rest stays as single cells.
/// </summary>
internal static class MicroPageCompactor
{
    public static (List<MicroVoxelRegionDescriptor> Pages, List<(Cell Cell, ushort Material)> Single) Split(
        IEnumerable<(Cell Cell, ushort Material)> cells, int minimum = WorldLimits.CompactPageCells)
    {
        var grouped = new Dictionary<Cell, List<(Cell Cell, ushort Material)>>();
        foreach ((Cell cell, ushort material) in cells)
        {
            var key = new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4);
            if (!grouped.TryGetValue(key, out var page)) grouped[key] = page = [];
            page.Add((cell, material));
        }

        var pages = new List<MicroVoxelRegionDescriptor>();
        var single = new List<(Cell Cell, ushort Material)>();
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        foreach ((Cell key, var page) in grouped)
        {
            if (page.Count < minimum) { single.AddRange(page); continue; }
            Array.Clear(occupancy);
            Array.Clear(materials);
            // A later entry of the same cell wins.
            foreach ((Cell cell, ushort material) in page)
            {
                int index = (((cell.Y & 15) * 16) + (cell.Z & 15)) * 16 + (cell.X & 15);
                occupancy[index >> 6] |= 1UL << (index & 63);
                materials[index] = material;
            }
            int x = key.X * 16, y = key.Y * 16, z = key.Z * 16;
            pages.Add(MicroVoxelRegionDescriptor.Repeated(
                new MicroVoxelRegionBounds(x, y, z, x + 15, y + 15, z + 15), x, y, z, occupancy, materials));
        }
        return (pages, single);
    }

    /// <summary>
    /// What clearing these block boxes takes away: single microvoxels inside them and
    /// regions lying entirely in one of them.
    /// </summary>
    public static (long Cells, long Regions) CountInside(IEnumerable<Cell> microCells,
        IReadOnlyList<MicroVoxelRegionDescriptor> regions, IReadOnlyList<(Cell Min, Cell Max)> boxes)
    {
        var blocks = new HashSet<Cell>();
        var large = new List<(Cell Min, Cell Max)>();
        foreach ((Cell min, Cell max) in boxes)
            if (min == max) blocks.Add(min);
            else large.Add((min, max));

        bool Inside(Cell min, Cell max) => (min == max && blocks.Contains(min)) || large.Any(box =>
            min.X >= box.Min.X && min.Y >= box.Min.Y && min.Z >= box.Min.Z &&
            max.X <= box.Max.X && max.Y <= box.Max.Y && max.Z <= box.Max.Z);

        long cells = 0, inside = 0;
        foreach (Cell cell in microCells)
        {
            var block = new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4);
            if (Inside(block, block)) cells++;
        }
        foreach (MicroVoxelRegionDescriptor region in regions)
        {
            MicroVoxelRegionBounds b = region.Bounds;
            if (Inside(new Cell(b.MinX >> 4, b.MinY >> 4, b.MinZ >> 4), new Cell(b.MaxX >> 4, b.MaxY >> 4, b.MaxZ >> 4)))
                inside++;
        }
        return (cells, inside);
    }

    /// <summary>
    /// The regions with the given materials taken out. Changed lists the bounds of
    /// every region that differs, for redrawing.
    /// </summary>
    public static List<MicroVoxelRegionDescriptor> Without(
        IReadOnlyList<MicroVoxelRegionDescriptor> regions, IReadOnlySet<ushort> removed,
        List<MicroVoxelRegionBounds> changed)
    {
        var kept = new List<MicroVoxelRegionDescriptor>(regions.Count);
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        foreach (MicroVoxelRegionDescriptor region in regions)
        {
            if (region.Kind == MicroVoxelRegionKind.UniformMaterial)
            {
                if (removed.Contains(region.UniformMaterialId)) changed.Add(region.Bounds);
                else kept.Add(region);
                continue;
            }

            region.CopyPatternTemplate(occupancy, materials);
            bool differs = false, any = false;
            for (int index = 0; index < materials.Length; index++)
            {
                ulong bit = 1UL << (index & 63);
                if ((occupancy[index >> 6] & bit) == 0) continue;
                if (removed.Contains(materials[index])) { occupancy[index >> 6] &= ~bit; differs = true; }
                else any = true;
            }
            if (!differs) { kept.Add(region); continue; }
            changed.Add(region.Bounds);
            if (!any) continue;
            var rest = MicroVoxelRegionDescriptor.Repeated(region.Bounds, region.PatternOriginX,
                region.PatternOriginY, region.PatternOriginZ, occupancy, materials);
            if (rest.CountOccupied(rest.Bounds) > 0) kept.Add(rest);
        }
        return kept;
    }
}
