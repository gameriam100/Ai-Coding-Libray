namespace VoxelForge.Native;

internal static class VoxelShapeGeometryCacheDiagnostics
{
    public static void RunAll()
    {
        VerifyBakedShapeCacheIdentity();
        VerifyCoarseRenderReduction();
        VerifyPerBlockDefinitionLookup();
        VerifyCacheEvictionAndOversizedBypass();
        VerifyConcurrentCachePublication();
        VerifyFailedBuildCanRetry();
        VerifyStatisticsCounters();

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
    private static void VerifyPerBlockDefinitionLookup()
    {
        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        var voxelMaterials = new byte[16 * 16 * 16];
        voxelMaterials[0] = 1;
        string[] materials = ["stone", "glass"];
        var lookup = new BakedBlockShapeLookup();

        BakedBlockShape first = lookup.GetOrBake("custom-stone", shapeData, voxelMaterials, materials);
        for (int instance = 0; instance < 4096; instance++)
        {
            BakedBlockShape reused = lookup.GetOrBake("custom-stone", shapeData, voxelMaterials, materials);
            if (!ReferenceEquals(first, reused))
                throw new InvalidOperationException("Repeated placed instances of one block definition did not reuse the chunk snapshot's baked shape.");
        }

        if (lookup.Count != 1)
            throw new InvalidOperationException("Per-block lookup retained more than one entry for a repeated block definition.");

        BakedBlockShape second = lookup.GetOrBake("custom-glass", shapeData, voxelMaterials, ["stone", "glass"]);
        if (lookup.Count != 2 || !ReferenceEquals(first, second))
            throw new InvalidOperationException("Distinct block definitions must have independent lookup entries while still reusing globally cached immutable geometry.");
    }

    private static void VerifyBakedShapeCacheIdentity()
    {
        var sharedMaterials = new byte[16 * 16 * 16];
        var firstShapeData = new bool[16 * 16 * 16];
        var secondShapeData = new bool[16 * 16 * 16];
        firstShapeData[0] = true;
        firstShapeData[1] = true;
        secondShapeData[2] = true;
        secondShapeData[3] = true;

        BakedBlockShape firstShape = BakedBlockShape.For(firstShapeData, sharedMaterials, ["stone"]);
        BakedBlockShape secondShape = BakedBlockShape.For(secondShapeData, sharedMaterials, ["stone"]);
        if (ReferenceEquals(firstShape, secondShape) || firstShape.Quads.Length == 0 || secondShape.Quads.Length == 0)
            throw new InvalidOperationException("Different voxel shapes must not share a baked-shape cache entry.");

        var sameShapeData = new bool[16 * 16 * 16];
        sameShapeData[0] = true;
        sameShapeData[1] = true;
        var voxelMaterials = new byte[16 * 16 * 16];
        voxelMaterials[0] = 1;
        voxelMaterials[1] = 1;
        BakedBlockShape red = BakedBlockShape.For(sameShapeData, voxelMaterials, ["red", "blue"]);
        BakedBlockShape blue = BakedBlockShape.For(sameShapeData, voxelMaterials, ["green", "yellow"]);
        if (ReferenceEquals(red, blue) || red.Quads.Any(q => q.Material == byte.MaxValue) ||
            !red.Quads.Any(q => q.Material == 1) || !blue.Quads.Any(q => q.Material == 1))
            throw new InvalidOperationException("Different material-name configurations must not share baked geometry.");

        string[] mutableNames = ["first", "second"];
        BakedBlockShape beforeMutation = BakedBlockShape.For(sameShapeData, voxelMaterials, mutableNames);
        mutableNames[0] = "changed";
        BakedBlockShape afterMutation = BakedBlockShape.For(sameShapeData, voxelMaterials, ["first", "second"]);
        if (!ReferenceEquals(beforeMutation, afterMutation))
            throw new InvalidOperationException("Baked-shape cache keys must snapshot material-name configuration.");

        var mutableShape = new bool[16 * 16 * 16];
        mutableShape[0] = true;
        mutableShape[1] = true;
        BakedBlockShape shapeBeforeMutation = BakedBlockShape.For(mutableShape, null, null);
        mutableShape[0] = false;
        mutableShape[1] = false;
        mutableShape[2] = true;
        mutableShape[3] = true;
        BakedBlockShape shapeAfterMutation = BakedBlockShape.For(mutableShape, null, null);
        if (ReferenceEquals(shapeBeforeMutation, shapeAfterMutation) ||
            shapeBeforeMutation.Quads[0].U == shapeAfterMutation.Quads[0].U)
            throw new InvalidOperationException("Mutating voxel occupancy must invalidate its baked-shape cache entry.");

        var mutableVoxelMaterials = new byte[16 * 16 * 16];
        mutableVoxelMaterials[0] = 1;
        BakedBlockShape materialBeforeMutation = BakedBlockShape.For(sameShapeData, mutableVoxelMaterials, ["zero", "one"]);
        mutableVoxelMaterials[0] = 0;
        BakedBlockShape materialAfterMutation = BakedBlockShape.For(sameShapeData, mutableVoxelMaterials, ["zero", "one"]);
        if (ReferenceEquals(materialBeforeMutation, materialAfterMutation))
            throw new InvalidOperationException("Mutating per-voxel material IDs must invalidate baked material geometry.");
    }

    private static void VerifyCoarseRenderReduction()
    {
        var isolatedVoxel = new bool[16 * 16 * 16];
        isolatedVoxel[0] = true;
        BakedBlockShape retained = BakedBlockShape.For(isolatedVoxel, null, null);
        if (retained.Quads.Length != 6)
            throw new InvalidOperationException("An isolated source microvoxel must remain visible in the 3D block.");

        var shape = new bool[16 * 16 * 16];
        var voxelMaterials = new byte[16 * 16 * 16];
        // A mixed-color 2x2x2 group must retain its source material boundaries
        // instead of replacing the minority color with the majority color.
        int[] filled = [0, 1, 16, 17];
        foreach (int index in filled) shape[index] = true;
        voxelMaterials[0] = 0;
        voxelMaterials[1] = 1;
        voxelMaterials[16] = 1;
        voxelMaterials[17] = 1;

        BakedBlockShape reduced = BakedBlockShape.For(shape, voxelMaterials, ["minority", "majority"]);
        if (!reduced.Quads.Any(quad => quad.Material == 0) ||
            !reduced.Quads.Any(quad => quad.Material == 1))
            throw new InvalidOperationException("Mixed-color microvoxels must retain both source materials in the rendered 3D block.");
    }

    private static void VerifyCacheEvictionAndOversizedBypass()
    {
        var cache = new VoxelShapeGeometryCache();
        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(shapeData, null, null);
        const int fiveMiBVertices = (5 * 1024 * 1024) / PackedVoxelVertexBuilder.Stride;
        int firstBuilds = 0;
        int secondBuilds = 0;

        PackedVoxelVertex[] first = cache.GetOrAdd(shape, [101], () =>
        {
            firstBuilds++;
            return new PackedVoxelVertex[fiveMiBVertices];
        });
        PackedVoxelVertex[] second = cache.GetOrAdd(shape, [102], () =>
        {
            secondBuilds++;
            return new PackedVoxelVertex[fiveMiBVertices];
        });

        if (firstBuilds != 1 || secondBuilds != 1 || cache.Count != 1 ||
            cache.CachedBytes > 8L * 1024 * 1024)
            throw new InvalidOperationException("Cache did not evict the least-recently-used entry within its byte budget.");

        PackedVoxelVertex[] secondHit = cache.GetOrAdd(shape, [102], () =>
        {
            secondBuilds++;
            return new PackedVoxelVertex[fiveMiBVertices];
        });
        if (!ReferenceEquals(second, secondHit) || secondBuilds != 1)
            throw new InvalidOperationException("The most recently used cache entry was evicted unexpectedly.");

        PackedVoxelVertex[] firstAgain = cache.GetOrAdd(shape, [101], () =>
        {
            firstBuilds++;
            return new PackedVoxelVertex[fiveMiBVertices];
        });
        if (ReferenceEquals(first, firstAgain) || firstBuilds != 2 || cache.Count != 1)
            throw new InvalidOperationException("An evicted cache entry was not regenerated on demand.");

        long retainedBytes = cache.CachedBytes;
        int oversizedBuilds = 0;
        cache.GetOrAdd(shape, [103], () =>
        {
            oversizedBuilds++;
            return new PackedVoxelVertex[(8 * 1024 * 1024) / PackedVoxelVertexBuilder.Stride + 1];
        });
        if (oversizedBuilds != 1 || cache.CachedBytes != retainedBytes || cache.Count != 1)
            throw new InvalidOperationException("Oversized geometry should bypass the cache without evicting valid entries.");
    }

    private static void VerifyConcurrentCachePublication()
    {
        var cache = new VoxelShapeGeometryCache();
        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(shapeData, null, null);
        var results = new PackedVoxelVertex[16][];
        int builds = 0;
        Parallel.For(0, results.Length, index =>
        {
            results[index] = cache.GetOrAdd(shape, [77, 78], () =>
            {
                Interlocked.Increment(ref builds);
                Thread.SpinWait(100_000);
                return [new PackedVoxelVertex { Layer = 77 }];
            });
        });

        for (int index = 1; index < results.Length; index++)
            if (!ReferenceEquals(results[0], results[index]))
                throw new InvalidOperationException("Concurrent cache misses published different geometry arrays for one key.");
        if (builds != 1)
            throw new InvalidOperationException("Concurrent requests for one cache key generated duplicate geometry.");
        if (cache.Count != 1 || cache.CachedBytes != PackedVoxelVertexBuilder.Stride)
            throw new InvalidOperationException("Concurrent cache publication corrupted cache accounting.");

        VoxelShapeGeometryCacheStatistics statistics = cache.GetStatistics();
        if (statistics.CacheMisses != 1 || statistics.GeometryBuilds != 1 ||
            statistics.CoalescedRequests == 0 || statistics.EntryCount != 1)
            throw new InvalidOperationException("Concurrent cache statistics did not record the shared build.");
        long cacheHitsBefore = cache.GetStatistics().CacheHits;
        cache.GetOrAdd(shape, [77, 78], () => throw new InvalidOperationException("A cache hit unexpectedly rebuilt geometry."));
        if (cache.GetStatistics().CacheHits != cacheHitsBefore + 1)
            throw new InvalidOperationException("Cache-hit statistics were not incremented.");
    }


    private static void VerifyFailedBuildCanRetry()
    {
        var cache = new VoxelShapeGeometryCache();
        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(shapeData, null, null);
        int attempts = 0;

        bool failureObserved = false;
        try
        {
            cache.GetOrAdd(shape, [91], () =>
            {
                attempts++;
                throw new InvalidOperationException("Expected diagnostic factory failure.");
            });
        }
        catch (InvalidOperationException exception) when (
            exception.Message == "Expected diagnostic factory failure.")
        {
            failureObserved = true;
        }

        if (!failureObserved || attempts != 1 || cache.Count != 0 || cache.CachedBytes != 0)
            throw new InvalidOperationException("A failed geometry build left invalid cache state.");

        PackedVoxelVertex[] recovered = cache.GetOrAdd(shape, [91], () =>
        {
            attempts++;
            return [new PackedVoxelVertex { Layer = 91 }];
        });
        PackedVoxelVertex[] cached = cache.GetOrAdd(shape, [91], () =>
        {
            attempts++;
            return [];
        });

        if (!ReferenceEquals(recovered, cached) || attempts != 2 || cache.Count != 1)
            throw new InvalidOperationException("A failed geometry build did not permit a clean cached retry.");
    }

    private static void VerifyStatisticsCounters()
    {
        var cache = new VoxelShapeGeometryCache();
        var shapeData = new bool[16 * 16 * 16];
        shapeData[0] = true;
        BakedBlockShape shape = BakedBlockShape.For(shapeData, null, null);

        cache.GetOrAdd(shape, [1], () => [new PackedVoxelVertex { Layer = 1 }]);
        cache.GetOrAdd(shape, [1], () => throw new InvalidOperationException("A cache hit unexpectedly rebuilt geometry."));
        cache.GetOrAdd(shape, [2], () => Array.Empty<PackedVoxelVertex>());

        try
        {
            cache.GetOrAdd(shape, [3], () => throw new InvalidOperationException("Expected statistics failure."));
        }
        catch (InvalidOperationException exception) when (exception.Message == "Expected statistics failure.") { }

        VoxelShapeGeometryCacheStatistics statistics = cache.GetStatistics();
        if (statistics.CacheHits != 1 || statistics.CacheMisses != 3 ||
            statistics.GeometryBuilds != 3 || statistics.FailedBuilds != 1 ||
            statistics.BypassedEntries != 1 || statistics.Evictions != 0 ||
            statistics.EntryCount != 1 || statistics.CachedBytes != PackedVoxelVertexBuilder.Stride)
            throw new InvalidOperationException("Geometry-cache statistics did not match the measured cache operations.");
    }

}
