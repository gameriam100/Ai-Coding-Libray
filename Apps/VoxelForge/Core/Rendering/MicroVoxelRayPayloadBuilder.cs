using System.IO;
using System.Security.Cryptography;

namespace VoxelForge.Native;

/// <summary>
/// Converts compressed microvoxel descriptors into the renderer's existing grouped
/// 16³ DDA instances. Work is bounded to one 16-block render chunk at a time; a
/// repeated or uniform page template is prepared once and shared across its instances.
/// </summary>
internal static class MicroVoxelRayPayloadBuilder
{
    private const int ChunkEdge = 16;
    private const int MicroChunkEdge = ChunkEdge * MicroVoxelRegionStore.PageEdge;

    private sealed record PageTemplate(bool[] Occupancy, byte[] Materials, ushort Palette, string ShapeKey);

    public static void AddCompressedRegions(
        RayVoxelChunkDataBuilder builder,
        int chunkX,
        int chunkY,
        int chunkZ,
        IReadOnlyList<MicroVoxelRegionDescriptor> regions,
        IReadOnlyDictionary<ushort, int> materialLayerBases,
        byte[] parentBlockOccupancy,
        Func<int, int, int, byte>? getBlockLight,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(materialLayerBases);
        ArgumentNullException.ThrowIfNull(parentBlockOccupancy);
        if (parentBlockOccupancy.Length != 18 * 18 * 18)
            throw new ArgumentException("Parent-block occupancy must contain an 18³ halo.", nameof(parentBlockOccupancy));

        if (regions.Count == 0) return;

        MicroVoxelRegionBounds chunkBounds = GetChunkBounds(chunkX, chunkY, chunkZ);
        var fullPageTemplates = new Dictionary<MicroVoxelRegionDescriptor, PageTemplate>();
        var partialPageLayers = new Dictionary<(int X, int Y, int Z), int[]>();
        var pageMaterials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];

        foreach (MicroVoxelRegionDescriptor descriptor in regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!descriptor.Bounds.TryIntersect(chunkBounds, out MicroVoxelRegionBounds clipped))
                continue;

            int minPageX = FloorDiv(clipped.MinX, MicroVoxelRegionStore.PageEdge);
            int minPageY = FloorDiv(clipped.MinY, MicroVoxelRegionStore.PageEdge);
            int minPageZ = FloorDiv(clipped.MinZ, MicroVoxelRegionStore.PageEdge);
            int maxPageX = FloorDiv(clipped.MaxX, MicroVoxelRegionStore.PageEdge);
            int maxPageY = FloorDiv(clipped.MaxY, MicroVoxelRegionStore.PageEdge);
            int maxPageZ = FloorDiv(clipped.MaxZ, MicroVoxelRegionStore.PageEdge);

            for (int pageY = minPageY; ; pageY++)
            {
                for (int pageZ = minPageZ; ; pageZ++)
                {
                    for (int pageX = minPageX; ; pageX++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        MicroVoxelRegionBounds pageBounds = GetPageBounds(pageX, pageY, pageZ);
                        if (descriptor.Bounds.TryIntersect(pageBounds, out _) &&
                            descriptor.CountOccupied(pageBounds) > 0)
                        {
                            bool fullPage =
                                descriptor.Bounds.Contains(pageBounds.MinX, pageBounds.MinY, pageBounds.MinZ) &&
                                descriptor.Bounds.Contains(pageBounds.MaxX, pageBounds.MaxY, pageBounds.MaxZ);
                            long localX = (long)pageX - (long)chunkX * ChunkEdge;
                            long localY = (long)pageY - (long)chunkY * ChunkEdge;
                            long localZ = (long)pageZ - (long)chunkZ * ChunkEdge;
                            if ((ulong)localX >= ChunkEdge || (ulong)localY >= ChunkEdge || (ulong)localZ >= ChunkEdge)
                                throw new InvalidOperationException("A compressed page resolved outside its owning render chunk.");

                            if (fullPage)
                            {
                                if (!fullPageTemplates.TryGetValue(descriptor, out PageTemplate? template))
                                {
                                    descriptor.CopyFullPageMaterialTemplate(pageMaterials);
                                    template = BuildTemplate(pageMaterials, materialLayerBases);
                                    fullPageTemplates.Add(descriptor, template);
                                }

                                AddPage(builder, template, (int)localX, (int)localY, (int)localZ,
                                    pageX, pageY, pageZ, chunkX, chunkY, chunkZ,
                                    parentBlockOccupancy, getBlockLight);
                            }
                            else
                            {
                                var pageKey = (pageX, pageY, pageZ);
                                if (!partialPageLayers.TryGetValue(pageKey, out int[]? layers))
                                    partialPageLayers.Add(pageKey, layers = new int[MicroVoxelRegionDescriptor.PatternCellCount]);

                                int copied = descriptor.CopyPageMaterials(pageX, pageY, pageZ, pageMaterials);
                                if (copied == 0)
                                    throw new InvalidOperationException("A compressed page count changed while its immutable descriptor was being rendered.");

                                for (int index = 0; index < pageMaterials.Length; index++)
                                {
                                    ushort materialId = pageMaterials[index];
                                    if (materialId == 0) continue;
                                    if (!materialLayerBases.TryGetValue(materialId, out int layerBase))
                                        throw new InvalidDataException($"Microvoxel material ID {materialId} has no render-layer mapping.");
                                    if (layers[index] != 0)
                                        throw new InvalidOperationException("Compressed microvoxel descriptors overlap within one render page.");
                                    layers[index] = checked(layerBase + 1);
                                }
                            }
                        }

                        if (pageX == maxPageX) break;
                    }
                    if (pageZ == maxPageZ) break;
                }
                if (pageY == maxPageY) break;
            }
        }

        foreach (KeyValuePair<(int X, int Y, int Z), int[]> entry in partialPageLayers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (pageX, pageY, pageZ) = entry.Key;
            long localX = (long)pageX - (long)chunkX * ChunkEdge;
            long localY = (long)pageY - (long)chunkY * ChunkEdge;
            long localZ = (long)pageZ - (long)chunkZ * ChunkEdge;
            PageTemplate template = BuildTemplate(entry.Value);
            AddPage(builder, template, (int)localX, (int)localY, (int)localZ,
                pageX, pageY, pageZ, chunkX, chunkY, chunkZ,
                parentBlockOccupancy, getBlockLight);
        }
    }

    private static void AddPage(
        RayVoxelChunkDataBuilder builder,
        PageTemplate template,
        int localX,
        int localY,
        int localZ,
        int pageX,
        int pageY,
        int pageZ,
        int chunkX,
        int chunkY,
        int chunkZ,
        byte[] parentBlockOccupancy,
        Func<int, int, int, byte>? getBlockLight)
    {
        if (ChunkOccupancyRules.IsParentVolumeFullyOccluded(
            parentBlockOccupancy, localX, localY, localZ))
            return;

        builder.Add("micro", localX, localY, localZ,
            template.Occupancy, template.Materials,
            palette: template.Palette,
            blockLight: getBlockLight?.Invoke(pageX, pageY, pageZ) ?? 0,
            shapeKey: template.ShapeKey);
    }

    private static PageTemplate BuildTemplate(
        ReadOnlySpan<ushort> materialIds,
        IReadOnlyDictionary<ushort, int> materialLayerBases)
    {
        var layers = new int[MicroVoxelRegionDescriptor.PatternCellCount];
        for (int i = 0; i < materialIds.Length; i++)
        {
            ushort materialId = materialIds[i];
            if (materialId == 0) continue;
            if (!materialLayerBases.TryGetValue(materialId, out int layerBase))
                throw new InvalidDataException($"Microvoxel material ID {materialId} has no render-layer mapping.");
            layers[i] = checked(layerBase + 1);
        }
        return BuildTemplate(layers);
    }

    private static PageTemplate BuildTemplate(int[] layers)
    {
        int palette = int.MaxValue;
        for (int i = 0; i < layers.Length; i++)
            if (layers[i] != 0)
                palette = Math.Min(palette, layers[i] - 1);
        if (palette == int.MaxValue)
            throw new InvalidOperationException("An empty compressed page must not produce a ray-renderer instance.");
        palette = Math.Clamp(palette, 0, ushort.MaxValue);

        var occupied = new bool[MicroVoxelRegionDescriptor.PatternCellCount];
        var materials = new byte[MicroVoxelRegionDescriptor.PatternCellCount];
        for (int i = 0; i < layers.Length; i++)
        {
            int layer = layers[i];
            if (layer == 0) continue;
            occupied[i] = true;
            materials[i] = (byte)(Math.Clamp((int)Math.Round((layer - 1 - palette) / 3.0), 0, 254) + 1);
        }

        return new PageTemplate(
            occupied, materials, (ushort)palette,
            "micro:" + Convert.ToHexString(SHA256.HashData(materials)));
    }

    private static MicroVoxelRegionBounds GetChunkBounds(int chunkX, int chunkY, int chunkZ)
    {
        long minX = (long)chunkX * MicroChunkEdge;
        long minY = (long)chunkY * MicroChunkEdge;
        long minZ = (long)chunkZ * MicroChunkEdge;
        long maxX = minX + MicroChunkEdge - 1L;
        long maxY = minY + MicroChunkEdge - 1L;
        long maxZ = minZ + MicroChunkEdge - 1L;
        if (maxX < int.MinValue || maxY < int.MinValue || maxZ < int.MinValue ||
            minX > int.MaxValue || minY > int.MaxValue || minZ > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(chunkX), "Render chunk coordinates exceed the signed microvoxel domain.");

        return new MicroVoxelRegionBounds(
            (int)Math.Max(int.MinValue, minX),
            (int)Math.Max(int.MinValue, minY),
            (int)Math.Max(int.MinValue, minZ),
            (int)Math.Min(int.MaxValue, maxX),
            (int)Math.Min(int.MaxValue, maxY),
            (int)Math.Min(int.MaxValue, maxZ));
    }

    private static MicroVoxelRegionBounds GetPageBounds(int pageX, int pageY, int pageZ)
    {
        const int edge = MicroVoxelRegionStore.PageEdge;
        long minX = (long)pageX * edge;
        long minY = (long)pageY * edge;
        long minZ = (long)pageZ * edge;
        if (minX < int.MinValue || minY < int.MinValue || minZ < int.MinValue ||
            minX > int.MaxValue || minY > int.MaxValue || minZ > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(pageX), "Page coordinates exceed the signed microvoxel domain.");

        return new MicroVoxelRegionBounds(
            (int)minX, (int)minY, (int)minZ,
            (int)Math.Min(int.MaxValue, minX + edge - 1L),
            (int)Math.Min(int.MaxValue, minY + edge - 1L),
            (int)Math.Min(int.MaxValue, minZ + edge - 1L));
    }

    private static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        return remainder < 0 ? quotient - 1 : quotient;
    }
}
