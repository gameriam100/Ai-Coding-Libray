namespace VoxelForge.Native;

internal static class HierarchicalVoxelChunkDiagnostics
{
    public static void RunAll()
    {
        VerifyHierarchyTransitions();
        VerifyEmptyRegionStorageIsLazy();
        VerifyMaterialAndRevisionSemantics();
        VerifySignedWorldAddressing();
        VerifySnapshotIsolationAndDirtyBounds();
        VerifyPackedCopiesAndDenseMaterialPromotion();
        VerifyRandomizedHierarchyAgainstOracle();
    }

    private static void VerifyEmptyRegionStorageIsLazy()
    {
        var chunk = new HierarchicalVoxelChunk(new HierarchicalVoxelChunkKey(-1, 0, -1));
        if (chunk.AllocatedOccupancyStorageBytes != 0 || !chunk.IsEmpty ||
            chunk.GetTraversalStepSize(63, 0, 63, out ushort emptyMaterial) != 64 ||
            emptyMaterial != 0 ||
            chunk.IntersectsOccupiedBox(0, 0, 0, 63, 63, 63))
            throw new InvalidOperationException("An empty hierarchy region must answer queries without allocating occupancy arrays.");

        HierarchicalVoxelChunkSnapshot emptySnapshot = chunk.CaptureSnapshot();
        var voxelWords = new ulong[HierarchicalVoxelChunk.VoxelCount / 64];
        var twoCellWords = new ulong[HierarchicalVoxelChunk.TwoCellCount / 64];
        var eightCellWords = new ulong[HierarchicalVoxelChunk.EightCellCount / 64];
        emptySnapshot.CopyVoxelOccupancyTo(voxelWords);
        emptySnapshot.CopyTwoCellOccupancyTo(twoCellWords);
        emptySnapshot.CopyEightCellOccupancyTo(eightCellWords);
        if (voxelWords.Any(word => word != 0) ||
            twoCellWords.Any(word => word != 0) ||
            eightCellWords.Any(word => word != 0) ||
            chunk.AllocatedOccupancyStorageBytes != 0)
            throw new InvalidOperationException("An empty immutable snapshot must contain zero-filled arrays without retaining them in the live region.");

        chunk.SetVoxel(63, 63, 63, 23);
        if (chunk.AllocatedOccupancyStorageBytes == 0 ||
            chunk.GetTraversalStepSize(63, 63, 63, out ushort material) != 1 ||
            material != 23)
            throw new InvalidOperationException("The first occupied voxel must lazily allocate and populate hierarchy storage.");

        chunk.SetVoxel(63, 63, 63, 0);
        if (!chunk.IsEmpty || chunk.AllocatedOccupancyStorageBytes != 0 ||
            chunk.GetTraversalStepSize(63, 63, 63, out material) != 64 ||
            material != 0)
            throw new InvalidOperationException("Removing the final voxel must release the packed hierarchy arrays.");

        HierarchicalVoxelChunkSnapshot removal = chunk.CaptureSnapshotAndClearDirtyBounds();
        Array.Clear(voxelWords);
        removal.CopyVoxelOccupancyTo(voxelWords);
        if (voxelWords.Any(word => word != 0) ||
            removal.DirtyBounds is null ||
            chunk.AllocatedOccupancyStorageBytes != 0)
            throw new InvalidOperationException("A dirty empty-region removal snapshot must retain zero data but not live occupancy arrays.");
    }

    private static void VerifyHierarchyTransitions()
    {
        var chunk = new HierarchicalVoxelChunk(new HierarchicalVoxelChunkKey(0, 0, 0));
        if (!chunk.IsEmpty || chunk.Is64CellOccupied ||
            chunk.IsEightCellOccupied(0, 0, 0) || chunk.IsTwoCellOccupied(0, 0, 0))
            throw new InvalidOperationException("An empty region must have empty occupancy at every hierarchy level.");

        chunk.SetVoxel(1, 1, 1, 7);
        if (!chunk.IsVoxelOccupied(1, 1, 1) ||
            !chunk.IsTwoCellOccupied(0, 0, 0) ||
            !chunk.IsEightCellOccupied(7, 7, 7) ||
            !chunk.Is64CellOccupied ||
            chunk.OccupiedVoxelCount != 1 ||
            chunk.OccupiedEightCellCount != 1)
            throw new InvalidOperationException("A voxel insertion did not activate its 2³, 8³, and 64³ ancestors.");

        // A second voxel in the same 2³ cell must not double-count ancestors.
        chunk.SetVoxel(0, 0, 0, 9);
        if (chunk.OccupiedVoxelCount != 2 || chunk.OccupiedEightCellCount != 1)
            throw new InvalidOperationException("Multiple voxels in one 2³ cell changed ancestor counts incorrectly.");

        chunk.SetVoxel(2, 0, 0, 11);
        if (!chunk.IsTwoCellOccupied(2, 0, 0) ||
            !chunk.IsEightCellOccupied(2, 0, 0) ||
            chunk.OccupiedEightCellCount != 1)
            throw new InvalidOperationException("A second 2³ cell in one 8³ parent was not tracked correctly.");

        chunk.SetVoxel(8, 0, 0, 13);
        if (chunk.OccupiedEightCellCount != 2 ||
            !chunk.IsEightCellOccupied(8, 0, 0) ||
            !chunk.Is64CellOccupied)
            throw new InvalidOperationException("A second 8³ child was not reflected in the 64³ root.");

        chunk.SetVoxel(1, 1, 1, 0);
        if (!chunk.IsTwoCellOccupied(0, 0, 0) || !chunk.IsEightCellOccupied(0, 0, 0))
            throw new InvalidOperationException("Removing one voxel cleared a parent that still had occupied descendants.");

        chunk.SetVoxel(0, 0, 0, 0);
        if (chunk.IsTwoCellOccupied(0, 0, 0) || !chunk.IsEightCellOccupied(0, 0, 0))
            throw new InvalidOperationException("An emptied 2³ cell did not clear while its 8³ parent remained occupied.");

        chunk.SetVoxel(2, 0, 0, 0);
        if (chunk.IsEightCellOccupied(0, 0, 0) || chunk.OccupiedEightCellCount != 1)
            throw new InvalidOperationException("An emptied 8³ parent did not clear its occupancy bit.");

        chunk.SetVoxel(8, 0, 0, 0);
        if (!chunk.IsEmpty || chunk.Is64CellOccupied || chunk.OccupiedEightCellCount != 0)
            throw new InvalidOperationException("Removing the final voxel did not clear the complete hierarchy.");
    }

    private static void VerifyMaterialAndRevisionSemantics()
    {
        var chunk = new HierarchicalVoxelChunk(new HierarchicalVoxelChunkKey(1, -2, 3));
        if (chunk.SetVoxel(4, 5, 6, 0) || chunk.Revision != 0)
            throw new InvalidOperationException("Writing empty material to an empty voxel must be a no-op.");

        if (!chunk.SetVoxel(4, 5, 6, 23) || chunk.Revision != 1 ||
            chunk.GetMaterialId(4, 5, 6) != 23)
            throw new InvalidOperationException("Voxel insertion did not publish its material and revision.");

        if (chunk.SetVoxel(4, 5, 6, 23) || chunk.Revision != 1)
            throw new InvalidOperationException("Writing the existing material must not increment the revision.");

        if (!chunk.SetVoxel(4, 5, 6, 24) || chunk.Revision != 2 ||
            !chunk.IsVoxelOccupied(4, 5, 6) || chunk.GetMaterialId(4, 5, 6) != 24)
            throw new InvalidOperationException("Changing an occupied voxel's material changed occupancy or lost revision semantics.");

        if (!chunk.SetVoxel(4, 5, 6, 0) || chunk.Revision != 3 ||
            chunk.IsVoxelOccupied(4, 5, 6) || chunk.GetMaterialId(4, 5, 6) != 0)
            throw new InvalidOperationException("Clearing a voxel did not clear both occupancy and material.");
    }

    private static void VerifySignedWorldAddressing()
    {
        VerifyAddress(-1, -64, -65, -1, -1, -2, 63, 0, 63);
        VerifyAddress(0, 63, 64, 0, 0, 1, 0, 63, 0);
        VerifyAddress(int.MinValue, int.MaxValue, -1,
            -33554432, 33554431, -1, 0, 63, 63);

        static void VerifyAddress(
            int worldX, int worldY, int worldZ,
            int chunkX, int chunkY, int chunkZ,
            int localX, int localY, int localZ)
        {
            HierarchicalVoxelAddress address =
                HierarchicalVoxelChunkKey.FromWorld(worldX, worldY, worldZ);
            if (address.Chunk != new HierarchicalVoxelChunkKey(chunkX, chunkY, chunkZ) ||
                address.LocalX != localX || address.LocalY != localY || address.LocalZ != localZ ||
                address.WorldX != worldX || address.WorldY != worldY || address.WorldZ != worldZ)
                throw new InvalidOperationException(
                    $"Signed world-to-region mapping failed for ({worldX}, {worldY}, {worldZ}).");
        }
    }

    private static void VerifySnapshotIsolationAndDirtyBounds()
    {
        var chunk = new HierarchicalVoxelChunk(new HierarchicalVoxelChunkKey(-1, 2, -3));
        chunk.SetVoxel(2, 4, 6, 101);
        chunk.SetVoxel(9, 12, 15, 102);

        HierarchicalVoxelChunkSnapshot retained = chunk.CaptureSnapshot();
        HierarchicalVoxelBounds expected = new(2, 4, 6, 9, 12, 15);
        if (retained.DirtyBounds != expected || retained.Revision != 2)
            throw new InvalidOperationException("Snapshot did not capture the accumulated dirty bounds and revision.");

        HierarchicalVoxelChunkSnapshot consumed = chunk.CaptureSnapshotAndClearDirtyBounds();
        if (consumed.DirtyBounds != expected || chunk.CaptureSnapshot().DirtyBounds is not null)
            throw new InvalidOperationException("Dirty-bound consumption was not atomic or did not clear the pending bounds.");

        chunk.SetVoxel(2, 4, 6, 201);
        chunk.SetVoxel(40, 41, 42, 103);
        chunk.SetVoxel(40, 41, 42, 0);
        HierarchicalVoxelChunkSnapshot updated = chunk.CaptureSnapshot();

        if (retained.GetMaterialId(2, 4, 6) != 101 ||
            retained.GetMaterialId(9, 12, 15) != 102 ||
            !retained.IsVoxelOccupied(2, 4, 6) ||
            updated.GetMaterialId(2, 4, 6) != 201 ||
            updated.Revision != 5 ||
            updated.DirtyBounds != new HierarchicalVoxelBounds(2, 4, 6, 40, 41, 42))
            throw new InvalidOperationException("An immutable snapshot changed after the source region was edited.");
    }

    private static void VerifyPackedCopiesAndDenseMaterialPromotion()
    {
        var chunk = new HierarchicalVoxelChunk(new HierarchicalVoxelChunkKey(0, 0, 0));
        for (int index = 0; index < 8192; index++)
        {
            int x = index & 63;
            int z = (index >> 6) & 63;
            int y = index >> 12;
            chunk.SetVoxel(x, y, z, (ushort)((index % 254) + 1));
        }

        HierarchicalVoxelChunkSnapshot snapshot = chunk.CaptureSnapshot();
        var voxelWords = new ulong[HierarchicalVoxelChunk.VoxelCount / 64];
        var twoWords = new ulong[HierarchicalVoxelChunk.TwoCellCount / 64];
        var eightWords = new ulong[HierarchicalVoxelChunk.EightCellCount / 64];
        var materials = new ushort[HierarchicalVoxelChunk.VoxelCount];
        snapshot.CopyVoxelOccupancyTo(voxelWords);
        snapshot.CopyTwoCellOccupancyTo(twoWords);
        snapshot.CopyEightCellOccupancyTo(eightWords);
        snapshot.CopyMaterialIdsTo(materials);

        if (snapshot.OccupiedVoxelCount != 8192 ||
            materials[0] != 1 || materials[8191] != (ushort)((8191 % 254) + 1) ||
            (voxelWords[0] & 1UL) == 0 ||
            !snapshot.IsTwoCellOccupied(0, 0, 0) ||
            !snapshot.IsEightCellOccupied(0, 0, 0))
            throw new InvalidOperationException("Packed occupancy/material copies failed after sparse-to-dense material promotion.");

        // The destination tail is intentionally outside the copied payload.
        var oversized = new ulong[voxelWords.Length + 1];
        oversized[^1] = ulong.MaxValue;
        snapshot.CopyVoxelOccupancyTo(oversized);
        if (oversized[^1] != ulong.MaxValue)
            throw new InvalidOperationException("A hierarchy copy overwrote the caller's destination tail.");
    }

    private static void VerifyRandomizedHierarchyAgainstOracle()
    {
        var random = new Random(0x564F5845);
        var chunk = new HierarchicalVoxelChunk(new HierarchicalVoxelChunkKey(-7, 4, 12));
        var expectedMaterials = new ushort[HierarchicalVoxelChunk.VoxelCount];
        var twoCounts = new int[HierarchicalVoxelChunk.TwoCellCount];
        var eightCounts = new int[HierarchicalVoxelChunk.EightCellCount];

        for (int edit = 0; edit < 12000; edit++)
        {
            int index = random.Next(HierarchicalVoxelChunk.VoxelCount);
            int x = index & 63;
            int z = (index >> 6) & 63;
            int y = index >> 12;
            ushort material = (ushort)random.Next(0, 12);
            chunk.SetVoxel(x, y, z, material);
            expectedMaterials[index] = material;
        }

        int occupied = 0;
        Array.Clear(twoCounts, 0, twoCounts.Length);
        Array.Clear(eightCounts, 0, eightCounts.Length);
        for (int index = 0; index < expectedMaterials.Length; index++)
        {
            ushort material = expectedMaterials[index];
            if (material == 0)
                continue;

            occupied++;
            int x = index & 63;
            int z = (index >> 6) & 63;
            int y = index >> 12;
            twoCounts[(x >> 1) + 32 * ((z >> 1) + 32 * (y >> 1))]++;
        }

        for (int y = 0; y < 32; y++)
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
        {
            int twoIndex = x + 32 * (z + 32 * y);
            if (twoCounts[twoIndex] == 0)
                continue;
            int eightIndex = (x >> 2) + 8 * ((z >> 2) + 8 * (y >> 2));
            eightCounts[eightIndex]++;
        }

        var snapshot = chunk.CaptureSnapshot();
        if (snapshot.OccupiedVoxelCount != occupied ||
            snapshot.OccupiedEightCellCount != eightCounts.Count(value => value != 0) ||
            snapshot.Is64CellOccupied != (occupied != 0))
            throw new InvalidOperationException("Randomized edits produced incorrect aggregate occupancy counts.");

        for (int index = 0; index < expectedMaterials.Length; index++)
        {
            int x = index & 63;
            int z = (index >> 6) & 63;
            int y = index >> 12;
            ushort expected = expectedMaterials[index];
            if (snapshot.IsVoxelOccupied(x, y, z) != (expected != 0) ||
                snapshot.GetMaterialId(x, y, z) != expected)
                throw new InvalidOperationException("Randomized fine occupancy/material data disagreed with the dense oracle.");
        }

        for (int y = 0; y < 32; y++)
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
        {
            int twoIndex = x + 32 * (z + 32 * y);
            if (snapshot.IsTwoCellOccupied(x * 2, y * 2, z * 2) != (twoCounts[twoIndex] != 0))
                throw new InvalidOperationException("Randomized 2³ occupancy summary disagreed with the dense oracle.");
        }

        for (int y = 0; y < 8; y++)
        for (int z = 0; z < 8; z++)
        for (int x = 0; x < 8; x++)
        {
            int eightIndex = x + 8 * (z + 8 * y);
            if (snapshot.IsEightCellOccupied(x * 8, y * 8, z * 8) != (eightCounts[eightIndex] != 0))
                throw new InvalidOperationException("Randomized 8³ occupancy summary disagreed with the dense oracle.");
        }
    }
}
