namespace VoxelForge.Native;

internal static class HierarchicalVoxelWorldStoreDiagnostics
{
    public static void RunAll()
    {
        VerifyResolutionSeparatedLazyHydration();
        VerifyBatchCoalescingAndDirtySnapshots();
        VerifyInvalidationRehydratesBackingStores();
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

        if (store.TryGetMaterial(VoxelResolution.WholeBlock, 1, 2, 3, out blockMaterial) != true ||
            blockMaterial != 17 || hydrationCount != 2)
            throw new InvalidOperationException("A repeated query unexpectedly rehydrated an existing region.");

        store.SetVoxel(VoxelResolution.WholeBlock, 1, 2, 3, 31);
        if (!store.TryGetMaterial(VoxelResolution.MicroVoxel, 1, 2, 3, out microMaterial) ||
            microMaterial != 29)
            throw new InvalidOperationException("A whole-block edit leaked into the microvoxel coordinate layer.");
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
