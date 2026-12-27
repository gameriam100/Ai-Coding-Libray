using System.IO;
using System.Linq;

namespace VoxelForge.Native;

/// <summary>
/// Turns generated output into one edit: the whole world changes at once, after the
/// workers are done. Safe on a worker, reads only its arguments.
/// </summary>
internal static class VolumeGenerationMerge
{
    private const int Edge = MicroVoxelRegionStore.PageEdge;

    /// <summary>One generated 16³ page as a pattern region.</summary>
    public static MicroVoxelRegionDescriptor ToRegion(VolumeGenerationPage page)
    {
        MicroVoxelRegionBounds bounds = PageBounds(page.PageX, page.PageY, page.PageZ);
        MicroVoxelRegionDescriptor region = MicroVoxelRegionDescriptor.Repeated(
            bounds, bounds.MinX, bounds.MinY, bounds.MinZ, page.Occupancy.Span, page.Materials.Span);
        if (region.CountOccupied(bounds) != page.OccupiedCount)
            throw new InvalidDataException("A generated page's occupancy count does not match its payload.");
        return region;
    }

    /// <summary>True when a region would put a small block where the player is.</summary>
    public static bool Buries(IReadOnlyList<MicroVoxelRegionDescriptor> additions, PlayerVolume player)
    {
        MicroVoxelRegionBounds body = player.MicroBounds();
        return additions.Any(region => region.IntersectsOccupied(body));
    }

    /// <summary>
    /// The edit that adds the regions to what was captured. Null when they would
    /// overlap small blocks that are already there.
    /// </summary>
    public static EditStep? Compile(EditSource source, IReadOnlyList<MicroVoxelRegionDescriptor> additions,
        CancellationToken token = default)
    {
        var added = new MicroVoxelRegionStore();
        added.AddDescriptors(additions);
        foreach (Cell block in source.Pages.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (added.Intersects(PageBounds(block.X, block.Y, block.Z))) return null;
        }

        var merged = new MicroVoxelRegionStore();
        merged.Swap(source.Regions, source.RegionCells);
        foreach (MicroVoxelRegionDescriptor region in additions)
        {
            token.ThrowIfCancellationRequested();
            if (source.Regions.Length > 0 && merged.Intersects(region.Bounds)) return null;
        }
        merged.AddDescriptors(additions);

        var target = new EditStep();
        if (additions.Count == 0) return target;
        target.Regions = [.. merged.CaptureDescriptors()];
        target.RegionCells = merged.OccupiedCount;
        return target;
    }

    private static MicroVoxelRegionBounds PageBounds(int x, int y, int z)
    {
        int minX = checked(x * Edge), minY = checked(y * Edge), minZ = checked(z * Edge);
        return new MicroVoxelRegionBounds(minX, minY, minZ,
            checked(minX + Edge - 1), checked(minY + Edge - 1), checked(minZ + Edge - 1));
    }
}
