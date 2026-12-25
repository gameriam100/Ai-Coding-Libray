namespace VoxelForge.Native;

internal static class HierarchicalVoxelWorldStoreDiagnostics
{
    public static void RunAll()
    {
        VerifyResolutionSeparatedLazyHydration();
        VerifyEmptyReadRegionsStaySparse();
        VerifyHierarchicalTraversalSteps();
        VerifyHierarchicalOccupiedBoxQueries();
        VerifySparseCanonicalOccupancyCandidates();
        VerifyBatchCoalescingAndDirtySnapshots();
        VerifyBackingMutationOrdering();
        VerifyInvalidationRehydratesBackingStores();
        VerifyWorldReplacementClearsBothResolutions();
        VerifyCachedHierarchyTracksCompressedPageMaterialization();
        VerifySignedCoordinates();
        VerifyRandomizedMutationsAgainstOracle();
    }

    private static void VerifyResolutionSeparatedLazyHydration()
    {
        var backing = new Dictionary<(VoxelResolution Resolution, int X, int Y, int Z), ushort>
        {
            [(VoxelResolution.WholeBlock, 1, 2, 3)] = 17,
            [(VoxelResolution.MicroVoxel, 1, 2, 3)] = 29
        };
        int hydrationCount = 0;
        var store = CreateStore(backing, () => hydrationCount++);

        if (!store.TryGetMaterial(VoxelResolution.WholeBlock, 1, 2, 3, out ushort blockMaterial) ||
            blockMaterial != 17)
            throw new InvalidOperationException("Whole-block region hydration did not restore the backing material.");
        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 1, 2, 3, out ushort microMaterial) ||
            microMaterial != 29)
            throw new InvalidOperationException("Microvoxel region hydration did not restore the backing material.");
        if (hydrationCount != 2 || store.MaterializedRegionCount != 2)
            throw new InvalidOperationException("Each resolution must lazily materialize its own 64³ region exactly once.");
        if (store.CaptureDirtySnapshots().Count != 0)
            throw new InvalidOperationException("Hydrating a region from its backing store must establish a clean baseline, not report a world edit.");

        if (store.TryGetMaterial(VoxelResolution.WholeBlock, 1, 2, 3, out blockMaterial) != true ||
            blockMaterial != 17 || hydrationCount != 2)
            throw new InvalidOperationException("A repeated query unexpectedly rehydrated an existing region.");

        store.SetVoxel(VoxelResolution.WholeBlock, 1, 2, 3, 31);
        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 1, 2, 3, out microMaterial) ||
            microMaterial != 29)
            throw new InvalidOperationException("A whole-block edit leaked into the microvoxel coordinate layer.");
    }

    private static void VerifyEmptyReadRegionsStaySparse()
    {
        int hydrationCount = 0;
        var store = new HierarchicalVoxelWorldStore((_, _, _) => hydrationCount++);

        int step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, -1, 7, -1, out ushort material);
        if (step != 64 || material != 0)
            throw new InvalidOperationException("An empty read-only region must report the coarse 64³ skip.");
        if (store.TryGetMaterial(VoxelResolution.WholeBlock, -2, 7, -2, out material) ||
            material != 0)
            throw new InvalidOperationException("An empty negative-region lookup must remain empty.");
        if (store.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock, -16, 0, -16, -1, 15, -1))
            throw new InvalidOperationException("An empty read-only AABB query reported occupied content.");
        if (store.IntersectsOccupiedCells(
            VoxelResolution.WholeBlock, [(-1, 7, -1), (-2, 7, -2)]))
            throw new InvalidOperationException("An empty sparse candidate query reported occupied content.");

        if (hydrationCount != 1 || store.MaterializedRegionCount != 0 ||
            store.CachedEmptyRegionCount != 1)
            throw new InvalidOperationException("Repeated empty reads must hydrate once and retain only a compact negative cache entry.");

        store.SetVoxel(VoxelResolution.WholeBlock, -1, 7, -1, 17);
        if (!store.TryGetMaterial(VoxelResolution.WholeBlock, -1, 7, -1, out material) ||
            material != 17 || hydrationCount != 2 ||
            store.MaterializedRegionCount != 1 || store.CachedEmptyRegionCount != 0)
            throw new InvalidOperationException("A write into a negatively cached region did not rehydrate and materialize canonical content.");

        store.SetVoxel(VoxelResolution.WholeBlock, -1, 7, -1, 0);
        if (store.MaterializedRegionCount != 1)
            throw new InvalidOperationException("A dirty empty region must remain cached until its removal snapshot is published.");
        IReadOnlyList<HierarchicalVoxelWorldRegionSnapshot> snapshots = store.CaptureDirtySnapshots();
        if (snapshots.Count != 1 || store.MaterializedRegionCount != 0 ||
            store.CachedEmptyRegionCount != 1)
            throw new InvalidOperationException("Publishing an empty-region removal snapshot must release its arrays and preserve a compact negative cache entry.");

        int revision = checked((int)store.Revision);
        store.Invalidate(VoxelResolution.WholeBlock);
        if (store.CachedEmptyRegionCount != 0 || store.Revision <= revision)
            throw new InvalidOperationException("Invalidation must discard negative cache entries and advance the store revision.");
        if (store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, -1, 7, -1, out material) != 64 ||
            material != 0 || hydrationCount != 3)
            throw new InvalidOperationException("The first read after invalidation must rehydrate from the current backing source.");
    }

    private static void VerifyHierarchicalTraversalSteps()
    {
        var store = new HierarchicalVoxelWorldStore((_, _, _) => { });
        int step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, 0, 0, 0, out ushort material);
        if (step != 64 || material != 0)
            throw new InvalidOperationException("An empty 64³ region must be skipped as one hierarchy cell.");

        store.SetVoxel(VoxelResolution.WholeBlock, 0, 0, 0, 17);
        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, 63, 63, 63, out material);
        if (step != 8 || material != 0)
            throw new InvalidOperationException("An empty 8³ parent inside an occupied 64³ region must be skipped.");

        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, 2, 0, 0, out material);
        if (step != 2 || material != 0)
            throw new InvalidOperationException("An empty 2³ parent inside an occupied 8³ group must be skipped.");

        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, 1, 0, 0, out material);
        if (step != 1 || material != 0)
            throw new InvalidOperationException("An occupied 2³ parent must fall through to an empty fine voxel.");

        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, 0, 0, 0, out material);
        if (step != 1 || material != 17)
            throw new InvalidOperationException("A fine occupied voxel must return its canonical material.");

        store.SetVoxel(VoxelResolution.MicroVoxel, -1, -1, -1, 29);
        step = store.GetTraversalStepSize(
            VoxelResolution.MicroVoxel, -1, -1, -1, out material);
        if (step != 1 || material != 29)
            throw new InvalidOperationException("Hierarchical traversal must preserve signed microvoxel addressing.");

        store.SetVoxel(VoxelResolution.WholeBlock, -64, 0, 0, 23);
        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, -65, 0, 0, out material);
        if (step != 64 || material != 0)
            throw new InvalidOperationException("A signed empty 64³ region must use floor-aligned boundaries.");
        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, -9, 0, 0, out material);
        if (step != 8 || material != 0)
            throw new InvalidOperationException("Negative 8³ parent cells must align down from the signed world coordinate.");
        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, -62, 0, 0, out material);
        if (step != 2 || material != 0)
            throw new InvalidOperationException("Negative 2³ parent cells must align down from the signed world coordinate.");
        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, -63, 0, 0, out material);
        if (step != 1 || material != 0)
            throw new InvalidOperationException("A negative fine cell sharing an occupied 2³ parent must not be skipped.");
        step = store.GetTraversalStepSize(
            VoxelResolution.WholeBlock, -64, 0, 0, out material);
        if (step != 1 || material != 23)
            throw new InvalidOperationException("Negative fine occupied cells must return their canonical material.");
    }

    private static void VerifyHierarchicalOccupiedBoxQueries()
    {
        var store = new HierarchicalVoxelWorldStore((_, _, _) => { });
        if (store.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock, 0, 0, 0, 15, 15, 15))
            throw new InvalidOperationException("An empty render-chunk AABB must not be considered occupied.");

        store.SetVoxel(VoxelResolution.WholeBlock, 3, 4, 5, 11);
        if (!store.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock, 0, 0, 0, 15, 15, 15))
            throw new InvalidOperationException("The hierarchy missed an occupied voxel inside a render-chunk AABB.");
        if (store.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock, 16, 0, 0, 31, 15, 15))
            throw new InvalidOperationException("The hierarchy reported an adjacent empty render-chunk AABB as occupied.");

        store.SetVoxel(VoxelResolution.WholeBlock, 64, 7, 9, 12);
        if (!store.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock, 60, 0, 0, 70, 15, 15))
            throw new InvalidOperationException("A world AABB spanning a 64³ region boundary missed its occupied cell.");

        store.SetVoxel(VoxelResolution.WholeBlock, -1, 3, -1, 13);
        if (!store.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock, -16, 0, -16, -1, 15, -1))
            throw new InvalidOperationException("Signed negative render-chunk bounds failed hierarchical occupancy lookup.");

        store.SetVoxel(VoxelResolution.MicroVoxel, 8, 8, 8, 21);
        if (store.IntersectsOccupiedBox(
            VoxelResolution.WholeBlock, 8, 8, 8, 8, 8, 8) ||
            !store.IntersectsOccupiedBox(
                VoxelResolution.MicroVoxel, 8, 8, 8, 8, 8, 8))
            throw new InvalidOperationException("Occupied-box queries leaked between whole-block and microvoxel layers.");
    }

    private static void VerifySparseCanonicalOccupancyCandidates()
    {
        var store = new HierarchicalVoxelWorldStore((_, _, _) => { });
        var emptyCandidates = new[]
        {
            (-65, 17, 64),
            (63, 63, -64)
        };
        if (store.IntersectsOccupiedCells(VoxelResolution.MicroVoxel, emptyCandidates))
            throw new InvalidOperationException("An empty sparse candidate set was reported as occupied.");

        store.SetVoxel(VoxelResolution.MicroVoxel, -65, 17, 64, 29);
        if (!store.IntersectsOccupiedCells(
            VoxelResolution.MicroVoxel,
            [(63, 63, -64), (-65, 17, 64)]))
            throw new InvalidOperationException("Sparse candidate validation missed a signed microvoxel in a neighboring 64³ region.");

        if (store.IntersectsOccupiedCells(
            VoxelResolution.WholeBlock,
            [(-65, 17, 64)]))
            throw new InvalidOperationException("Sparse candidate validation leaked occupancy between resolution layers.");

        store.SetVoxel(VoxelResolution.MicroVoxel, -65, 17, 64, 0);
        if (store.IntersectsOccupiedCells(
            VoxelResolution.MicroVoxel,
            [(-65, 17, 64)]))
            throw new InvalidOperationException("Sparse candidate validation retained a removed microvoxel.");
    }

    private static void VerifyBatchCoalescingAndDirtySnapshots()
    {
        var store = new HierarchicalVoxelWorldStore((_, _, _) => { });
        int changed = store.ApplyBatch(
        [
            new(VoxelResolution.WholeBlock, 2, 3, 4, 11),
            new(VoxelResolution.WholeBlock, 2, 3, 4, 12),
            new(VoxelResolution.WholeBlock, 3, 3, 4, 13),
            new(VoxelResolution.WholeBlock, 3, 3, 4, 13)
        ]);

        if (changed != 2 ||
            store.TryGetMaterial(VoxelResolution.WholeBlock, 2, 3, 4, out ushort first) != true ||
            first != 12 ||
            store.TryGetMaterial(VoxelResolution.WholeBlock, 3, 3, 4, out ushort second) != true ||
            second != 13)
            throw new InvalidOperationException("Batched mutations must coalesce duplicate coordinates using the last value.");

        IReadOnlyList<HierarchicalVoxelWorldRegionSnapshot> snapshots = store.CaptureDirtySnapshots();
        if (snapshots.Count != 1 ||
            snapshots[0].Resolution != VoxelResolution.WholeBlock ||
            snapshots[0].Snapshot.Revision != 2 ||
            snapshots[0].Snapshot.DirtyBounds != new HierarchicalVoxelBounds(2, 3, 4, 3, 3, 4))
            throw new InvalidOperationException("A dirty region snapshot did not preserve its revision and merged local bounds.");
        if (store.CaptureDirtySnapshots().Count != 0)
            throw new InvalidOperationException("Capturing dirty snapshots must consume only the captured dirty bounds.");
    }

    private static void VerifyBackingMutationOrdering()
    {
        ushort backingMaterial = 7;
        bool backingWriteSawHydratedRegion = false;
        var store = new HierarchicalVoxelWorldStore((resolution, key, chunk) =>
        {
            if (resolution != VoxelResolution.WholeBlock ||
                key != new HierarchicalVoxelChunkKey(0, 0, 0))
                return;
            chunk.SetVoxel(4, 5, 6, backingMaterial);
        });

        store.ApplyBatch(
            [new HierarchicalVoxelMutation(VoxelResolution.WholeBlock, 4, 5, 6, 11)],
            () =>
            {
                // The callback represents the legacy persistence/backing write.
                // It must run after the canonical region has been hydrated, so
                // the existing data is not lost when the first edit arrives.
                backingWriteSawHydratedRegion =
                    store.MaterializedRegionCount == 1 && backingMaterial == 7;
                backingMaterial = 11;
            });

        if (!backingWriteSawHydratedRegion || backingMaterial != 11 ||
            !store.TryGetMaterial(VoxelResolution.WholeBlock, 4, 5, 6, out ushort result) ||
            result != 11)
            throw new InvalidOperationException("Canonical edits must hydrate old state before committing the backing write and hierarchy mutation.");

        long revision = store.Revision;
        bool threw = false;
        try
        {
            store.ApplyBatch(
                [new HierarchicalVoxelMutation(VoxelResolution.WholeBlock, 5, 5, 6, 12)],
                () => throw new InvalidOperationException("Expected backing write failure."));
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        if (!threw || store.Revision != revision ||
            store.TryGetMaterial(VoxelResolution.WholeBlock, 5, 5, 6, out _))
            throw new InvalidOperationException("A failed backing write must not publish a partial hierarchical mutation.");
    }

    private static void VerifyInvalidationRehydratesBackingStores()
    {
        var backing = new Dictionary<(VoxelResolution Resolution, int X, int Y, int Z), ushort>
        {
            [(VoxelResolution.MicroVoxel, 17, 18, 19)] = 41
        };
        var store = CreateStore(backing, null);
        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 17, 18, 19, out ushort before) || before != 41)
            throw new InvalidOperationException("Initial microvoxel hydration failed.");

        backing[(VoxelResolution.MicroVoxel, 17, 18, 19)] = 42;
        store.Invalidate(VoxelResolution.MicroVoxel);
        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 17, 18, 19, out ushort after) || after != 42)
            throw new InvalidOperationException("Invalidating a layer did not force hydration from the updated backing store.");

        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 17, 18, 19, out after) ||
            after != 42 || store.MaterializedRegionCount != 1)
            throw new InvalidOperationException("Rehydrated regions were not retained after their first refreshed query.");
    }


    private static void VerifyWorldReplacementClearsBothResolutions()
    {
        var backing = new Dictionary<(VoxelResolution Resolution, int X, int Y, int Z), ushort>
        {
            [(VoxelResolution.WholeBlock, 5, 6, 7)] = 13,
            [(VoxelResolution.MicroVoxel, 80, 96, 112)] = 23
        };
        int hydrationCount = 0;
        var store = CreateStore(backing, () => hydrationCount++);

        if (!store.TryGetMaterial(VoxelResolution.WholeBlock, 5, 6, 7, out ushort blockBefore) ||
            blockBefore != 13 ||
            !store.TryGetMaterial(VoxelResolution.MicroVoxel, 80, 96, 112, out ushort microBefore) ||
            microBefore != 23)
            throw new InvalidOperationException("Initial project layers did not hydrate into the hierarchy.");

        backing[(VoxelResolution.WholeBlock, 5, 6, 7)] = 31;
        backing[(VoxelResolution.MicroVoxel, 80, 96, 112)] = 41;
        long revisionBeforeClear = store.Revision;
        store.Clear();

        if (store.MaterializedRegionCount != 0 || store.CachedEmptyRegionCount != 0 ||
            store.Revision <= revisionBeforeClear)
            throw new InvalidOperationException("A project replacement must discard cached regions for both resolutions.");

        if (!store.TryGetMaterial(VoxelResolution.WholeBlock, 5, 6, 7, out ushort blockAfter) ||
            blockAfter != 31 ||
            !store.TryGetMaterial(VoxelResolution.MicroVoxel, 80, 96, 112, out ushort microAfter) ||
            microAfter != 41 ||
            hydrationCount != 4 ||
            store.MaterializedRegionCount != 2)
            throw new InvalidOperationException("The first post-replacement query must hydrate both layers from the new project data.");
    }


    private static void VerifyCachedHierarchyTracksCompressedPageMaterialization()
    {
        var backing = new MicroVoxelRegionStore();
        backing.AddUniform(new MicroVoxelRegionBounds(0, 0, 0, 31, 15, 15), materialId: 7);
        MicroVoxelPageMaterialization? materializedPage = null;

        var store = new HierarchicalVoxelWorldStore((resolution, key, chunk) =>
        {
            if (resolution != VoxelResolution.MicroVoxel ||
                key != new HierarchicalVoxelChunkKey(0, 0, 0))
                return;

            for (int y = 0; y < 16; y++)
            for (int z = 0; z < 16; z++)
            for (int x = 0; x < 32; x++)
            {
                ushort materialId = 0;
                if (x < 16 && materializedPage is not null)
                {
                    int index = (y * 16 + z) * 16 + x;
                    if ((materializedPage.Occupancy[index >> 6] &
                        (1UL << (index & 63))) != 0)
                        materialId = materializedPage.Materials[index];
                }
                else
                {
                    backing.TryGetMaterial(x, y, z, out materialId);
                }

                if (materialId != 0)
                    chunk.SetVoxel(x, y, z, materialId);
            }
        });

        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 4, 3, 2, out ushort before) ||
            before != 7 || store.MaterializedRegionCount != 1)
            throw new InvalidOperationException(
                "The hierarchy did not hydrate the compressed microvoxel region before page materialization.");

        int editedIndex = (3 * 16 + 2) * 16 + 4;
        if (!store.SetVoxel(
            VoxelResolution.MicroVoxel, 4, 3, 2, 9,
            applyBackingMutation: () =>
            {
                materializedPage = backing.MaterializePage(0, 0, 0)
                    ?? throw new InvalidOperationException("The compressed page did not materialize.");
                materializedPage.Materials[editedIndex] = 9;
            }))
            throw new InvalidOperationException("The canonical edit did not update the cached hierarchy.");

        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 4, 3, 2, out ushort edited) ||
            edited != 9)
            throw new InvalidOperationException(
                "A warm hierarchy cache did not receive the edited material after compressed-page copy-on-write.");

        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 5, 3, 2, out ushort samePageNeighbor) ||
            samePageNeighbor != 7 ||
            !store.TryGetMaterial(VoxelResolution.MicroVoxel, 20, 3, 2, out ushort compressedNeighbor) ||
            compressedNeighbor != 7)
            throw new InvalidOperationException(
                "Materializing and editing one compressed page changed untouched cells in that page or the remaining descriptor.");

        if (backing.TryGetMaterial(4, 3, 2, out _) ||
            !backing.TryGetMaterial(20, 3, 2, out ushort remainingDescriptorMaterial) ||
            remainingDescriptorMaterial != 7 ||
            materializedPage is null || materializedPage.Count != MicroVoxelRegionStore.PageCellCount ||
            store.MaterializedRegionCount != 1)
            throw new InvalidOperationException(
                "Compressed-page copy-on-write did not preserve the expected materialized-page and descriptor split.");
    }

    private static void VerifySignedCoordinates()
    {
        var store = new HierarchicalVoxelWorldStore((_, _, _) => { });
        var mutations = new[]
        {
            new HierarchicalVoxelMutation(VoxelResolution.WholeBlock, -1, -64, -65, 53),
            new HierarchicalVoxelMutation(VoxelResolution.MicroVoxel, int.MinValue, int.MaxValue, -1, 59)
        };
        if (store.ApplyBatch(mutations) != 2 ||
            !store.TryGetMaterial(VoxelResolution.WholeBlock, -1, -64, -65, out ushort first) || first != 53 ||
            !store.TryGetMaterial(VoxelResolution.MicroVoxel, int.MinValue, int.MaxValue, -1, out ushort second) || second != 59)
            throw new InvalidOperationException("The world mutation store failed signed or extreme coordinate addressing.");
    }

    private static void VerifyRandomizedMutationsAgainstOracle()
    {
        var store = new HierarchicalVoxelWorldStore((_, _, _) => { });
        var expected = new Dictionary<(VoxelResolution Resolution, int X, int Y, int Z), ushort>();
        var random = new Random(0x574F524C);
        var mutations = new List<HierarchicalVoxelMutation>(6000);

        for (int i = 0; i < 6000; i++)
        {
            VoxelResolution resolution = random.Next(2) == 0
                ? VoxelResolution.WholeBlock
                : VoxelResolution.MicroVoxel;
            int x = random.Next(-96, 97);
            int y = random.Next(-80, 81);
            int z = random.Next(-96, 97);
            ushort material = (ushort)random.Next(0, 15);
            mutations.Add(new HierarchicalVoxelMutation(resolution, x, y, z, material));
            expected[(resolution, x, y, z)] = material;
        }

        store.ApplyBatch(mutations);
        foreach (KeyValuePair<(VoxelResolution Resolution, int X, int Y, int Z), ushort> entry in expected)
        {
            bool found = store.TryGetMaterial(
                entry.Key.Resolution, entry.Key.X, entry.Key.Y, entry.Key.Z, out ushort actual);
            if (found != (entry.Value != 0) || actual != entry.Value)
                throw new InvalidOperationException("Randomized canonical mutations disagreed with the dense coordinate oracle.");
        }
    }

    private static HierarchicalVoxelWorldStore CreateStore(
        IReadOnlyDictionary<(VoxelResolution Resolution, int X, int Y, int Z), ushort> backing,
        Action? onHydrate)
    {
        return new HierarchicalVoxelWorldStore((resolution, key, chunk) =>
        {
            onHydrate?.Invoke();
            foreach (KeyValuePair<(VoxelResolution Resolution, int X, int Y, int Z), ushort> entry in backing)
            {
                if (entry.Key.Resolution != resolution)
                    continue;
                HierarchicalVoxelAddress address =
                    HierarchicalVoxelChunkKey.FromWorld(entry.Key.X, entry.Key.Y, entry.Key.Z);
                if (address.Chunk == key)
                    chunk.SetVoxel(address.LocalX, address.LocalY, address.LocalZ, entry.Value);
            }
        });
    }
}
