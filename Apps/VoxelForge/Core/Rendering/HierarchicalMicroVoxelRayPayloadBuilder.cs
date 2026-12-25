using System.Security.Cryptography;

namespace VoxelForge.Native;

/// <summary>
/// Coalesces a fully materialized 4×4×4 set of 16³ tiny-voxel pages into one
/// packed 64³ hierarchical ray region when it replaces 64 distinct page shapes.
/// Small material palettes use 1/2/4-bit texels; complex palettes use 8-bit.
/// Compressed/repeated pages and sparse or light-varying regions stay on 16³.
/// </summary>
internal static class HierarchicalMicroVoxelRayPayloadBuilder
{
    private const int PageEdge = 16;
    private const int PageVoxelCount = PageEdge * PageEdge * PageEdge;
    private const int PagesPerRegion = 4;
    private const int RegionEdge = PageEdge * PagesPerRegion;
    private const int RegionVoxelCount = RegionEdge * RegionEdge * RegionEdge;

    private sealed record Page((int X, int Y, int Z) Key, int[] Layers);

    public static HashSet<(int X, int Y, int Z)> AddMaterializedRegions(
        RayVoxelChunkDataBuilder builder,
        IReadOnlyDictionary<(int X, int Y, int Z), int[]> materializedPages,
        byte[] parentBlockOccupancy,
        int chunkX,
        int chunkY,
        int chunkZ,
        Func<int, int, int, byte> getBlockLight,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(materializedPages);
        ArgumentNullException.ThrowIfNull(parentBlockOccupancy);
        ArgumentNullException.ThrowIfNull(getBlockLight);
        if (parentBlockOccupancy.Length != 18 * 18 * 18)
            throw new ArgumentException("Parent-block occupancy must contain an 18³ halo.", nameof(parentBlockOccupancy));

        var grouped = new Dictionary<
            (int X, int Y, int Z),
            List<KeyValuePair<(int X, int Y, int Z), int[]>>>();

        foreach (KeyValuePair<(int X, int Y, int Z), int[]> entry in materializedPages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = entry.Key;
            if ((uint)key.X >= 16 || (uint)key.Y >= 16 || (uint)key.Z >= 16)
                throw new ArgumentOutOfRangeException(nameof(materializedPages),
                    "Materialized page coordinates must be local to one 16³ render chunk.");
            if (entry.Value.Length != PageVoxelCount)
                throw new ArgumentException("Each materialized page must contain exactly 4,096 material-layer values.",
                    nameof(materializedPages));

            var regionKey = (key.X >> 2, key.Y >> 2, key.Z >> 2);
            if (!grouped.TryGetValue(regionKey, out var pages))
                grouped.Add(regionKey, pages = new List<KeyValuePair<(int X, int Y, int Z), int[]>>(64));
            pages.Add(entry);
        }

        var consumed = new HashSet<(int X, int Y, int Z)>();
        foreach (KeyValuePair<(int X, int Y, int Z), List<KeyValuePair<(int X, int Y, int Z), int[]>>> region in grouped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (region.Value.Count != 64)
                continue;

            var orderedPages = new Page?[64];
            var uniquePatterns = new HashSet<string>(StringComparer.Ordinal);
            int regionPalette = int.MaxValue;
            int maximumLayer = 0;
            bool canMerge = true;

            foreach (KeyValuePair<(int X, int Y, int Z), int[]> pageEntry in region.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pageKey = pageEntry.Key;
                if (ChunkOccupancyRules.IsParentVolumeFullyOccluded(
                    parentBlockOccupancy, pageKey.X, pageKey.Y, pageKey.Z))
                {
                    canMerge = false;
                    break;
                }

                int pageIndex = (pageKey.X & 3) +
                    PagesPerRegion * ((pageKey.Z & 3) + PagesPerRegion * (pageKey.Y & 3));
                if (orderedPages[pageIndex] is not null)
                {
                    canMerge = false;
                    break;
                }

                int palette = int.MaxValue;
                foreach (int layer in pageEntry.Value)
                {
                    if (layer <= 0) continue;
                    palette = Math.Min(palette, layer - 1);
                    maximumLayer = Math.Max(maximumLayer, layer);
                }
                if (palette == int.MaxValue)
                {
                    canMerge = false;
                    break;
                }

                palette = Math.Clamp(palette, 0, ushort.MaxValue);
                byte[] encoded = EncodePage(pageEntry.Value, palette);
                string shapeKey = Convert.ToHexString(SHA256.HashData(encoded));
                uniquePatterns.Add(shapeKey);
                regionPalette = Math.Min(regionPalette, palette);
                orderedPages[pageIndex] = new Page(pageKey, pageEntry.Value);
            }

            // The packed fine texture ranges from 32 KiB to 256 KiB. Do not
            // replace a dense region with a 64³ proxy when the old 16³ page
            // textures are already deduplicated locally across the 4³ group.
            if (!canMerge || uniquePatterns.Count != 64 || orderedPages.Any(page => page is null))
                continue;

            regionPalette = Math.Clamp(regionPalette, 0, ushort.MaxValue);
            if (maximumLayer > 0 &&
                Math.Round((maximumLayer - 1 - regionPalette) / 3.0) > 254)
                continue;

            int regionX = region.Key.X * PagesPerRegion;
            int regionY = region.Key.Y * PagesPerRegion;
            int regionZ = region.Key.Z * PagesPerRegion;
            byte regionBlockLight = getBlockLight(
                checked(chunkX * 16 + regionX),
                checked(chunkY * 16 + regionY),
                checked(chunkZ * 16 + regionZ));

            // A single per-instance light value is used by the ray shader. Only
            // merge when the 4³ parent blocks share that value, preserving the
            // old per-page light result without introducing a larger light map.
            for (int y = 0; y < PagesPerRegion && canMerge; y++)
            for (int z = 0; z < PagesPerRegion && canMerge; z++)
            for (int x = 0; x < PagesPerRegion; x++)
            {
                byte light = getBlockLight(
                    checked(chunkX * 16 + regionX + x),
                    checked(chunkY * 16 + regionY + y),
                    checked(chunkZ * 16 + regionZ + z));
                if (light == regionBlockLight) continue;
                canMerge = false;
                break;
            }
            if (!canMerge)
                continue;

            var regionMaterials = new byte[RegionVoxelCount];
            foreach (Page? page in orderedPages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page is null)
                {
                    canMerge = false;
                    break;
                }

                int pageOriginX = (page.Key.X & 3) * PageEdge;
                int pageOriginY = (page.Key.Y & 3) * PageEdge;
                int pageOriginZ = (page.Key.Z & 3) * PageEdge;
                for (int localY = 0; localY < PageEdge && canMerge; localY++)
                for (int localZ = 0; localZ < PageEdge && canMerge; localZ++)
                for (int localX = 0; localX < PageEdge && canMerge; localX++)
                {
                    int sourceIndex = localX + PageEdge * (localZ + PageEdge * localY);
                    int layer = page.Layers[sourceIndex];
                    if (layer <= 0) continue;

                    int relative = (int)Math.Round((layer - 1 - regionPalette) / 3.0);
                    if ((uint)relative > 254)
                    {
                        canMerge = false;
                        break;
                    }

                    int destinationX = pageOriginX + localX;
                    int destinationY = pageOriginY + localY;
                    int destinationZ = pageOriginZ + localZ;
                    int destinationIndex = destinationX + RegionEdge *
                        (destinationZ + RegionEdge * destinationY);
                    regionMaterials[destinationIndex] = (byte)(relative + 1);
                }
                if (!canMerge) break;
            }
            if (!canMerge)
                continue;

            string regionShapeKey = "micro64:" +
                Convert.ToHexString(SHA256.HashData(regionMaterials));
            builder.AddHierarchicalRegion(
                regionX, regionY, regionZ,
                regionMaterials,
                checked((ushort)regionPalette),
                regionBlockLight,
                regionShapeKey);

            foreach (Page? page in orderedPages)
                if (page is not null)
                    consumed.Add(page.Key);
        }

        return consumed;
    }

    private static byte[] EncodePage(int[] layers, int palette)
    {
        var encoded = new byte[PageVoxelCount];
        for (int i = 0; i < layers.Length; i++)
        {
            int layer = layers[i];
            if (layer <= 0) continue;
            int relative = (int)Math.Round((layer - 1 - palette) / 3.0);
            encoded[i] = (byte)(Math.Clamp(relative, 0, 254) + 1);
        }
        return encoded;
    }
}
