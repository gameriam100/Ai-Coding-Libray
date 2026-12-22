namespace VoxelForge.Native;

internal static class VoxelRegionTrackingDiagnostics
{
    public static void RunAll()
    {
        var tracker = new VoxelRegionChangeTracker();
        var normal = new VoxelRegionKey(VoxelResolution.WholeBlock, -1, 2, 0);
        var micro = new VoxelRegionKey(VoxelResolution.MicroVoxel, -1, 2, 0);

        tracker.MarkDirty(normal);
        tracker.MarkDirty(micro);
        if (tracker.DirtyRegionCount != 2 || tracker.GetVersion(normal) != 1 || tracker.GetVersion(micro) != 1)
            throw new InvalidOperationException("Voxel resolutions must track dirty regions independently.");

        long capturedVersion = tracker.GetVersion(normal);
        tracker.MarkDirty(normal);
        if (tracker.Acknowledge(normal, capturedVersion))
            throw new InvalidOperationException("A stale snapshot must not acknowledge a newer region version.");
        if (!tracker.IsDirty(normal) || tracker.GetVersion(normal) != 2)
            throw new InvalidOperationException("A stale acknowledgement cleared a dirty region.");

        if (!tracker.Acknowledge(normal, 2) || tracker.IsDirty(normal))
            throw new InvalidOperationException("A current snapshot should acknowledge its region.");
        if (!tracker.IsDirty(micro))
            throw new InvalidOperationException("Acknowledging one resolution must not clear another.");

        VoxelRegionChangeTracker clone = tracker.Clone();
        tracker.AcknowledgeAll();
        if (!clone.IsDirty(micro) || tracker.DirtyRegionCount != 0)
            throw new InvalidOperationException("Cloned dirty-region state must be independent.");

        Console.WriteLine("PASS: shared voxel region versions, stale snapshot rejection, resolution isolation, and cloning.");
    }
}
