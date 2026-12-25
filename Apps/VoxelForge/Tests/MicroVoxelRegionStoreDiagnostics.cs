namespace VoxelForge.Native;

internal static class MicroVoxelRegionStoreDiagnostics
{
    public static void RunAll()
    {
        VerifyHugeUniformRegionStaysCompressed();
        VerifyPageCopyOnWritePreservesUntouchedRegions();
        VerifyMaterializeThenEditAndRemove();
        VerifyRepeatedPatternLookupAndCopyOnWrite();
        VerifyEmptyRepeatedPageIsNotOccupied();
        VerifyNegativePageCoordinates();
        VerifyOverlapAndPatternValidation();
        VerifyDisjointSplitAndOccupancyAccounting();
        VerifyOverflowDoesNotPartiallyInsert();
        VerifyReplaceAllRejectsInvalidSetsAtomically();
        VerifyBulkPageReplacementPreservesOccupancy();
        VerifyBoundedRemovalPreservesRemainders();
        Console.WriteLine("PASS: compressed microvoxel regions, bounded page copy-on-write, pattern indexing, and descriptor-aware selection removal.");
    }

    private static void VerifyHugeUniformRegionStaysCompressed()
    {
        var store = new MicroVoxelRegionStore();
        var bounds = new MicroVoxelRegionBounds(-2_000, 0, 0, 1_999, 99_999, 0);
        store.AddUniform(bounds, 7);

        Require(store.RegionCount == 1, "A 400-million-cell uniform strip must remain one descriptor.");
        Require(store.OccupiedCount == 400_000_000L, "Uniform region occupancy must use 64-bit exact accounting.");
        Require(store.TryGetMaterial(-2_000, 0, 0, out ushort first) && first == 7,
            "The first uniform-region coordinate must return its material.");
        Require(store.TryGetMaterial(1_999, 99_999, 0, out ushort last) && last == 7,
            "The final uniform-region coordinate must return its material.");
        Require(!store.TryGetMaterial(2_000, 99_999, 0, out _),
            "Coordinates outside a compressed region must be empty.");
    }

    private static void VerifyPageCopyOnWritePreservesUntouchedRegions()
    {
        var store = new MicroVoxelRegionStore();
        var bounds = new MicroVoxelRegionBounds(-2_000, 0, 0, 1_999, 99_999, 0);
        store.AddUniform(bounds, 11);
        long before = store.OccupiedCount;

        MicroVoxelPageMaterialization? page = store.MaterializePage(0, 0, 0);
        Require(page is not null, "Editing inside a compressed uniform region must materialize the touched page.");
        Require(page!.Count == 256, "A 16³ page intersecting a one-cell-thick strip must contain 16×16 occupied cells.");
        Require(store.OccupiedCount == before - page.Count,
            "Materialization must transfer occupancy out of the region descriptor without losing cells.");
        Require(store.RegionCount <= 6,
            "Removing one page from a cuboid must produce no more than six remainder descriptors.");
        Require(store.TryGetMaterial(32, 5, 0, out ushort untouched) && untouched == 11,
            "A distant unedited coordinate must remain compressed and queryable.");

        int index = (8 * 16 + 0) * 16 + 3;
        Require(page.Materials[index] == 11 &&
                (page.Occupancy[index >> 6] & (1UL << (index & 63))) != 0,
            "The copied page must contain the correct material and occupancy bit.");

        page.Materials[index] = 23;
        Require(store.TryGetMaterial(32, 8, 0, out ushort stillOriginal) && stillOriginal == 11,
            "Mutating a materialized page must not mutate the remaining compressed descriptor outside that page.");
    }


    private static void VerifyMaterializeThenEditAndRemove()
    {
        var store = new MicroVoxelRegionStore();
        store.AddUniform(new MicroVoxelRegionBounds(0, 0, 0, 31, 15, 15), 3);
        long initialCount = store.OccupiedCount;

        MicroVoxelPageMaterialization? page = store.MaterializePage(0, 0, 0);
        Require(page is not null && page.Count == 4_096,
            "The first page of a two-page region must materialize completely.");

        int index = (2 * 16 + 3) * 16 + 4;
        ushort removedMaterial = page.Materials[index];
        Require(removedMaterial == 3, "The materialized page must retain the descriptor's material.");
        page.Occupancy[index >> 6] &= ~(1UL << (index & 63));
        page.Materials[index] = 0;

        Require(store.OccupiedCount == initialCount - page.Count,
            "The descriptor must retain only occupancy outside the materialized page.");
        Require(store.TryGetMaterial(20, 2, 3, out ushort untouched) && untouched == 3,
            "The next page must remain compressed after the first page is edited.");
    }

    private static void VerifyRepeatedPatternLookupAndCopyOnWrite()
    {
        var store = new MicroVoxelRegionStore();
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        SetPatternCell(occupancy, materials, 0, 0, 0, 4);
        SetPatternCell(occupancy, materials, 1, 0, 0, 9);
        SetPatternCell(occupancy, materials, 15, 15, 15, 12);

        var bounds = new MicroVoxelRegionBounds(-17, -3, -1, 18, 16, 18);
        store.AddRepeated(bounds, -16, -16, -16, occupancy, materials);
        long originalCount = store.OccupiedCount;

        // The source arrays are copied; subsequent caller changes cannot mutate the descriptor.
        Array.Clear(occupancy);
        Array.Clear(materials);
        Require(store.TryGetMaterial(-16, 0, 0, out ushort a) && a == 4,
            "Repeated pattern origin/material lookup failed inside the region bounds.");
        Require(store.TryGetMaterial(-15, 0, 0, out ushort b) && b == 9,
            "Repeated pattern adjacent material lookup failed inside the region bounds.");
        Require(!store.TryGetMaterial(-14, 0, 0, out _),
            "An unoccupied template position must remain empty.");

        MicroVoxelPageMaterialization? page = store.MaterializePage(-1, -1, -1);
        Require(page is not null, "A repeated pattern page must materialize on demand.");
        Require(store.OccupiedCount == originalCount - page!.Count,
            "Repeated pattern materialization must preserve total occupied positions.");
        Require(store.TryGetMaterial(0, 0, 0, out ushort remaining) && remaining == 4,
            "Pattern data outside the edited page must remain compressed and queryable.");
    }


    private static void VerifyEmptyRepeatedPageIsNotOccupied()
    {
        var store = new MicroVoxelRegionStore();
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        SetPatternCell(occupancy, materials, 0, 0, 0, 4);
        store.AddRepeated(
            new MicroVoxelRegionBounds(1, 0, 0, 16, 0, 0),
            0, 0, 0, occupancy, materials);

        Require(!store.HasOccupiedIn(new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15)),
            "A partial page containing only empty pattern positions must not be reported occupied.");
        Require(store.HasOccupiedIn(new MicroVoxelRegionBounds(16, 0, 0, 31, 15, 15)),
            "The adjacent page containing the repeated occupied position must report occupancy.");
    }

    private static void VerifyNegativePageCoordinates()
    {
        var store = new MicroVoxelRegionStore();
        store.AddUniform(new MicroVoxelRegionBounds(-17, -17, -17, -1, -1, -1), 5);

        MicroVoxelPageMaterialization? page = store.MaterializePage(-1, -1, -1);
        Require(page is not null, "Negative page coordinates must find compressed data.");
        Require(page!.Count == 4_096,
            "The negative page [-16..-1]³ must contain all 16³ cells.");

        int localIndex = (15 * 16 + 15) * 16 + 15;
        Require(page.Materials[localIndex] == 5 &&
                (page.Occupancy[localIndex >> 6] & (1UL << (localIndex & 63))) != 0,
            "The far corner of a negative page must map to local coordinate 15,15,15.");
    }

    private static void VerifyOverlapAndPatternValidation()
    {
        var store = new MicroVoxelRegionStore();
        store.AddUniform(new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15), 1);
        Expect<ArgumentException>(() =>
            store.AddUniform(new MicroVoxelRegionBounds(15, 0, 0, 30, 15, 15), 2),
            "Overlapping compressed regions must be rejected.");

        Expect<ArgumentException>(() => MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15),
            0, 0, 0, new ulong[1], new ushort[MicroVoxelRegionDescriptor.PatternCellCount]),
            "Repeated occupancy data with the wrong length must be rejected.");

        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        occupancy[0] = 1;
        Expect<ArgumentException>(() => MicroVoxelRegionDescriptor.Repeated(
            new MicroVoxelRegionBounds(0, 0, 0, 15, 15, 15),
            0, 0, 0, occupancy, materials),
            "An occupied pattern entry with material zero must be rejected.");
    }

    private static void VerifyDisjointSplitAndOccupancyAccounting()
    {
        var store = new MicroVoxelRegionStore();
        var original = new MicroVoxelRegionBounds(-32, -32, -32, 31, 31, 31);
        store.AddUniform(original, 6);
        long initial = original.CellCount;

        MicroVoxelPageMaterialization? page = store.MaterializePage(0, 0, 0);
        Require(page is not null && page.Count == 4_096,
            "Removing a fully contained page must materialize all 4,096 cells.");
        Require(store.OccupiedCount + page.Count == initial,
            "Region removal and page materialization must preserve total occupancy.");

        IReadOnlyList<MicroVoxelRegionDescriptor> descriptors = store.CaptureDescriptors();
        for (int i = 0; i < descriptors.Count; i++)
        for (int j = i + 1; j < descriptors.Count; j++)
            Require(!descriptors[i].Bounds.Intersects(descriptors[j].Bounds),
                "Page subtraction must leave pairwise-disjoint descriptor bounds.");

        Require(descriptors.Count == 6,
            "Removing one interior page from a cuboid must create six non-overlapping slabs.");
    }

    private static void VerifyBoundedRemovalPreservesRemainders()
    {
        var uniformStore = new MicroVoxelRegionStore();
        var uniformBounds = new MicroVoxelRegionBounds(-32, -32, -32, 31, 31, 31);
        uniformStore.AddUniform(uniformBounds, 17);
        var cut = new MicroVoxelRegionBounds(-8, -8, -8, 8, 8, 8);
        long removedUniform = uniformStore.RemoveOccupied(cut);
        Require(removedUniform == cut.CellCount,
            "Bounded uniform removal must return the exact number of removed cells.");
        Require(uniformStore.OccupiedCount == uniformBounds.CellCount - cut.CellCount,
            "Bounded uniform removal must update the 64-bit occupancy total.");
        Require(!uniformStore.TryGetMaterial(0, 0, 0, out _),
            "A removed uniform coordinate must become empty.");
        Require(uniformStore.TryGetMaterial(-32, 0, 0, out ushort left) && left == 17 &&
                uniformStore.TryGetMaterial(31, 0, 0, out ushort right) && right == 17 &&
                uniformStore.TryGetMaterial(0, 31, 0, out ushort top) && top == 17,
            "Uniform cells outside the removed selection must remain queryable.");
        Require(uniformStore.CaptureDescriptors().Count == 6,
            "Removing an interior selection from a uniform cuboid must leave six slabs.");

        var patternStore = new MicroVoxelRegionStore();
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        SetPatternCell(occupancy, materials, 0, 0, 0, 4);
        SetPatternCell(occupancy, materials, 1, 0, 0, 9);
        SetPatternCell(occupancy, materials, 15, 15, 15, 12);
        var patternBounds = new MicroVoxelRegionBounds(-32, -32, -32, 31, 31, 31);
        MicroVoxelRegionDescriptor descriptor = MicroVoxelRegionDescriptor.Repeated(
            patternBounds, -16, -16, -16, occupancy, materials);
        patternStore.AddDescriptor(descriptor);
        long expectedPatternRemoval = descriptor.CountOccupied(cut);
        long removedPattern = patternStore.RemoveOccupied(cut);
        Require(removedPattern == expectedPatternRemoval && removedPattern > 0,
            "Repeated-pattern removal must count only occupied pattern instances inside the selection.");
        Require(patternStore.OccupiedCount == descriptor.CountOccupied(patternBounds) - expectedPatternRemoval,
            "Repeated-pattern removal must preserve exact occupancy outside the selection.");
        Require(!patternStore.TryGetMaterial(0, 0, 0, out _) &&
                patternStore.TryGetMaterial(-16, 0, 0, out ushort first) && first == 4 &&
                patternStore.TryGetMaterial(-15, 0, 0, out ushort second) && second == 9,
            "Repeated-pattern selection removal must remove interior cells but preserve untouched pattern phases.");
        IReadOnlyList<MicroVoxelRegionDescriptor> remainders = patternStore.CaptureDescriptors();
        for (int i = 0; i < remainders.Count; i++)
        for (int j = i + 1; j < remainders.Count; j++)
            Require(!remainders[i].Bounds.Intersects(remainders[j].Bounds),
                "Bounded descriptor removal must leave pairwise-disjoint remainder bounds.");

        // Undo/redo and project reload persist the immutable remainder descriptors,
        // rather than materializing all cells. Restoring the post-clear snapshot
        // must preserve both the removed hole and the untouched material phases.
        var uniformRestored = new MicroVoxelRegionStore();
        uniformRestored.ReplaceAll(uniformStore.CaptureDescriptors());
        Require(uniformRestored.OccupiedCount == uniformStore.OccupiedCount &&
                !uniformRestored.TryGetMaterial(0, 0, 0, out _) &&
                uniformRestored.TryGetMaterial(-32, 0, 0, out ushort restoredUniform) &&
                restoredUniform == 17,
            "A bounded-clear uniform descriptor snapshot must round-trip without filling the removed hole.");

        var patternRestored = new MicroVoxelRegionStore();
        patternRestored.ReplaceAll(remainders);
        Require(patternRestored.OccupiedCount == patternStore.OccupiedCount &&
                !patternRestored.TryGetMaterial(0, 0, 0, out _) &&
                patternRestored.TryGetMaterial(-16, 0, 0, out ushort restoredFirst) &&
                restoredFirst == 4 &&
                patternRestored.TryGetMaterial(-15, 0, 0, out ushort restoredSecond) &&
                restoredSecond == 9,
            "A bounded-clear repeated-pattern descriptor snapshot must round-trip exact occupancy and material phases.");

        Require(uniformStore.RemoveOccupied(cut) == 0 &&
                patternStore.RemoveOccupied(cut) == 0,
            "Removing the same selection twice must be an idempotent no-op.");
    }

    private static void VerifyBulkPageReplacementPreservesOccupancy()
    {
        const int pagesPerAxis = 16;
        int pageCount = pagesPerAxis * pagesPerAxis * pagesPerAxis;
        var descriptors = new MicroVoxelRegionDescriptor[pageCount];
        int index = 0;
        for (int y = 0; y < pagesPerAxis; y++)
        for (int z = 0; z < pagesPerAxis; z++)
        for (int x = 0; x < pagesPerAxis; x++)
        {
            int minX = x * 16;
            int minY = y * 16;
            int minZ = z * 16;
            descriptors[index++] = MicroVoxelRegionDescriptor.Uniform(
                new MicroVoxelRegionBounds(
                    minX, minY, minZ,
                    minX + 15, minY + 15, minZ + 15),
                5);
        }

        var store = new MicroVoxelRegionStore();
        store.ReplaceAll(descriptors);
        Require(store.RegionCount == pageCount,
            "Bulk restore must retain each independent 16³ page descriptor.");
        Require(store.OccupiedCount == (long)pageCount * 4_096,
            "Bulk restore must preserve exact page occupancy.");
        Require(store.TryGetMaterial(255, 255, 255, out ushort material) && material == 5,
            "Bulk restore must publish its immutable lookup snapshot after validation.");
    }

    private static void VerifyReplaceAllRejectsInvalidSetsAtomically()
    {
        var store = new MicroVoxelRegionStore();
        store.AddUniform(new MicroVoxelRegionBounds(-16, 0, 0, -1, 15, 15), 1);
        var replacement = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(16, 0, 0, 31, 15, 15), 2);
        var overlapping = MicroVoxelRegionDescriptor.Uniform(
            new MicroVoxelRegionBounds(24, 0, 0, 39, 15, 15), 3);

        Expect<ArgumentException>(
            () => store.ReplaceAll([replacement, overlapping]),
            "An overlapping replacement set must be rejected.");
        Require(store.RegionCount == 1 && store.OccupiedCount == 4_096,
            "A failed region-set replacement must preserve the previous count and descriptor.");
        Require(store.TryGetMaterial(-1, 0, 0, out ushort material) && material == 1,
            "A failed region-set replacement must keep the previous material lookup intact.");
    }

    private static void VerifyOverflowDoesNotPartiallyInsert()
    {
        var store = new MicroVoxelRegionStore();
        var veryLarge = new MicroVoxelRegionBounds(
            int.MinValue, 0, 0,
            int.MaxValue, 2_147_483_646, 0);
        store.AddUniform(veryLarge, 13);
        long previousCount = store.OccupiedCount;

        Expect<OverflowException>(() => store.AddUniform(
            new MicroVoxelRegionBounds(
                int.MinValue, 0, 1,
                int.MaxValue, 2_147_483_646, 1),
            13),
            "Adding a region that overflows the aggregate 64-bit occupancy count must fail.");

        Require(store.RegionCount == 1 && store.OccupiedCount == previousCount,
            "An overflowing region insertion must leave descriptors and occupancy accounting unchanged.");
    }

    private static void SetPatternCell(
        ulong[] occupancy, ushort[] materials,
        int x, int y, int z, ushort material)
    {
        int index = (y * 16 + z) * 16 + x;
        occupancy[index >> 6] |= 1UL << (index & 63);
        materials[index] = material;
    }

    private static void Expect<TException>(Action action, string message)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
