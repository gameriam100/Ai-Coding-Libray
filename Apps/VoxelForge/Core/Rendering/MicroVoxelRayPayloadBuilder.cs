using System.IO;

namespace VoxelForge.Native;

/// <summary>
/// Turns compressed microvoxel descriptors into ray shapes for one 16-block render chunk.
/// A repeated or uniform page is prepared once and shared by every cell that uses it.
/// </summary>
internal static class MicroVoxelRayPayloadBuilder
{
    private const int ChunkEdge = 16;
    private const int MicroChunkEdge = ChunkEdge * MicroVoxelRegionStore.PageEdge;

    public static void AddCompressedRegions(
        RayChunkAssembler assembler,
        int chunkX,
        int chunkY,
        int chunkZ,
        IReadOnlyList<MicroVoxelRegionDescriptor> regions,
        IReadOnlyDictionary<ushort, int> materialLayerBases,
        byte[] parentBlockOccupancy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assembler);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(materialLayerBases);
        ArgumentNullException.ThrowIfNull(parentBlockOccupancy);
        if (parentBlockOccupancy.Length != 18 * 18 * 18)
            throw new ArgumentException("Parent-block occupancy must contain an 18³ halo.", nameof(parentBlockOccupancy));

        if (regions.Count == 0) return;

        MicroVoxelRegionBounds chunkBounds = GetChunkBounds(chunkX, chunkY, chunkZ);
        var fullPageTemplates = new Dictionary<MicroVoxelRegionDescriptor, RayShapeEntry>();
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

                            bool hidden = ChunkOccupancyRules.IsParentVolumeFullyOccluded(
                                parentBlockOccupancy, (int)localX, (int)localY, (int)localZ);
                            // A page enclosed by opaque cubes needs no work.
                            if (!hidden && fullPage)
                            {
                                if (!fullPageTemplates.TryGetValue(descriptor, out RayShapeEntry? template))
                                {
                                    descriptor.CopyFullPageMaterialTemplate(pageMaterials);
                                    var layers = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
                                    CopyLayers(pageMaterials, layers, materialLayerBases);
                                    template = (RayShapeEntry.From(layers) ?? throw new InvalidOperationException(
                                        "An empty compressed page must not produce a ray shape.")) with { Micro = true };
                                    fullPageTemplates.Add(descriptor, template);
                                }
                                assembler.Add((int)localX, (int)localY, (int)localZ, template);
                            }
                            else if (!hidden)
                            {
                                int copied = descriptor.CopyPageMaterials(pageX, pageY, pageZ, pageMaterials);
                                if (copied == 0)
                                    throw new InvalidOperationException("A compressed page count changed while its immutable descriptor was being rendered.");
                                CopyLayers(pageMaterials, assembler.Loose((int)localX, (int)localY, (int)localZ),
                                    materialLayerBases);
                            }
                        }

                        if (pageX == maxPageX) break;
                    }
                    if (pageZ == maxPageZ) break;
                }
                if (pageY == maxPageY) break;
            }
        }
    }

    private static void CopyLayers(ReadOnlySpan<ushort> materialIds, ushort[] layers,
        IReadOnlyDictionary<ushort, int> materialLayerBases)
    {
        for (int i = 0; i < materialIds.Length; i++)
        {
            ushort materialId = materialIds[i];
            if (materialId == 0) continue;
            if (!materialLayerBases.TryGetValue(materialId, out int layerBase))
                throw new InvalidDataException($"Microvoxel material ID {materialId} has no render-layer mapping.");
            layers[i] = checked((ushort)(layerBase + 1));
        }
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
