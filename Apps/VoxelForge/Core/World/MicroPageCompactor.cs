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
}
