namespace VoxelForge.Native;

internal static class GpuRangeAllocatorDiagnostics
{
    public static void RunAll()
    {
        VerifyAllocationAndCoalescing();
        VerifyGrowthPreservesExistingAllocations();
        VerifyInvalidReleaseIsRejected();
    }

    private static void VerifyAllocationAndCoalescing()
    {
        var allocator = new GpuRangeAllocator(128);
        if (!allocator.TryAllocate(64, out int first) || first != 0 ||
            !allocator.TryAllocate(32, out int second) || second != 64)
            throw new InvalidOperationException("GPU range allocator did not return the first free range.");

        allocator.Free(first, 64);
        allocator.Free(second, 32);
        if (!allocator.TryAllocate(96, out int combined) || combined != 0)
            throw new InvalidOperationException("Adjacent GPU ranges were not coalesced.");
    }

    private static void VerifyGrowthPreservesExistingAllocations()
    {
        var allocator = new GpuRangeAllocator(64);
        if (!allocator.TryAllocate(32, out int first) || first != 0)
            throw new InvalidOperationException("Initial GPU range allocation failed.");
        allocator.Grow(128);
        if (!allocator.TryAllocate(64, out int second) || second != 32)
            throw new InvalidOperationException("GPU range growth did not coalesce and expose its new capacity.");
        allocator.Free(first, 32);
        allocator.Free(second, 64);
        if (!allocator.TryAllocate(128, out int full) || full != 0)
            throw new InvalidOperationException("GPU range growth and coalescing lost free capacity.");
    }

    private static void VerifyInvalidReleaseIsRejected()
    {
        var allocator = new GpuRangeAllocator(64);
        if (!allocator.TryAllocate(32, out int offset))
            throw new InvalidOperationException("GPU range allocation failed.");
        allocator.Free(offset, 32);

        bool rejected = false;
        try { allocator.Free(offset, 32); }
        catch (InvalidOperationException) { rejected = true; }
        if (!rejected)
            throw new InvalidOperationException("GPU range allocator accepted a duplicate release.");
    }
}
