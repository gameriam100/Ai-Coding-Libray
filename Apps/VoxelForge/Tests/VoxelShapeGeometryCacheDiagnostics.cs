namespace VoxelForge.Native;

internal static class VoxelShapeGeometryCacheDiagnostics
{
    public static void RunAll()
    {
        var cache = new VoxelShapeGeometryCache();
        var voxels = new bool[16 * 16 * 16];
        voxels[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(voxels, null, null);
        int builds = 0;

        PackedVoxelVertex[] Build()
        {
            builds++;
            return [new PackedVoxelVertex { Layer = 3 }];
        }

        PackedVoxelVertex[] first = cache.GetOrAdd(shape, [3, 4, 5], Build);
        PackedVoxelVertex[] second = cache.GetOrAdd(shape, [3, 4, 5], Build);
        if (!ReferenceEquals(first, second) || builds != 1)
            throw new InvalidOperationException("Identical shape/material requests did not reuse cached geometry.");

        PackedVoxelVertex[] differentMaterial = cache.GetOrAdd(shape, [3, 4, 6], Build);
        if (ReferenceEquals(first, differentMaterial) || builds != 2)
            throw new InvalidOperationException("Different material-layer configurations shared cached geometry.");

        PackedVoxelVertex[] nullLayers = cache.GetOrAdd(shape, null, Build);
        PackedVoxelVertex[] emptyLayers = cache.GetOrAdd(shape, Array.Empty<int>(), Build);
        if (!ReferenceEquals(nullLayers, emptyLayers) || builds != 3)
            throw new InvalidOperationException("Null and empty material mappings should share the same default configuration.");

        int[] mutableLayers = [8, 9];
        PackedVoxelVertex[] beforeMutation = cache.GetOrAdd(shape, mutableLayers, Build);
        mutableLayers[0] = 99;
        PackedVoxelVertex[] afterMutation = cache.GetOrAdd(shape, [8, 9], Build);
        if (!ReferenceEquals(beforeMutation, afterMutation) || builds != 4)
            throw new InvalidOperationException("Cache keys must snapshot material-layer mappings.");

        if (cache.CachedBytes <= 0 || cache.Count != 4)
            throw new InvalidOperationException("Cached geometry accounting is inconsistent.");
    }
}
