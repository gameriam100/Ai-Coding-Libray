namespace VoxelForge.Native;

internal static class GpuRangeAllocatorDiagnostics
{
    public static void RunAll()
    {
        VerifyAllocationAndCoalescing();
        VerifyGrowthPreservesExistingAllocations();
        VerifyInPlaceResizePreservesOffset();
        VerifyInPlaceGrowthRequiresAdjacentSpace();
        VerifyReplacementKeepsOldRangeUntilCommit();
        VerifyInvalidReleaseIsRejected();
        VerifyResetCanShrink();
    }

    private static void VerifyResetCanShrink()
    {
        var allocator = new GpuRangeAllocator(128);
        allocator.TryAllocate(96, out _);
        allocator.Reset(64);
        if (allocator.Capacity != 64 || allocator.CanAllocate(65) || !allocator.TryAllocate(64, out int offset) || offset != 0)
            throw new InvalidOperationException("A reset must free every range and take the smaller capacity.");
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

    private static void VerifyInPlaceResizePreservesOffset()
    {
        var allocator = new GpuRangeAllocator(128);
        if (!allocator.TryAllocate(32, out int first) || first != 0 ||
            !allocator.TryAllocate(32, out int adjacent) || adjacent != 32)
            throw new InvalidOperationException("Initial GPU ranges could not be allocated for resize.");
        allocator.Free(adjacent, 32);

        if (!allocator.TryResizeInPlace(first, 32, 48) ||
            !allocator.AllocatedRanges.Any(range => range.Key == first && range.Value == 48))
            throw new InvalidOperationException("GPU range did not grow in place while adjacent space was free.");
        if (!allocator.TryResizeInPlace(first, 48, 24) ||
            !allocator.AllocatedRanges.Any(range => range.Key == first && range.Value == 24))
            throw new InvalidOperationException("GPU range did not shrink in place.");
        allocator.Free(first, 24);
        if (!allocator.TryAllocate(128, out int full) || full != 0)
            throw new InvalidOperationException("In-place resize lost or fragmented free GPU capacity.");
    }

    private static void VerifyInPlaceGrowthRequiresAdjacentSpace()
    {
        var allocator = new GpuRangeAllocator(128);
        if (!allocator.TryAllocate(32, out int first) ||
            !allocator.TryAllocate(32, out _))
            throw new InvalidOperationException("Initial GPU ranges could not be allocated for adjacency check.");
        if (allocator.TryResizeInPlace(first, 32, 64))
            throw new InvalidOperationException("GPU range grew in place across an occupied range.");
        if (!allocator.AllocatedRanges.Any(range => range.Key == first && range.Value == 32))
            throw new InvalidOperationException("Failed in-place growth modified the original allocation.");
    }

    private static void VerifyReplacementKeepsOldRangeUntilCommit()
    {
        var allocator = new GpuRangeAllocator(96);
        if (!allocator.TryAllocate(32, out int oldOffset) ||
            !allocator.TryAllocate(32, out int replacementOffset) ||
            oldOffset == replacementOffset)
            throw new InvalidOperationException("A replacement must receive a separate GPU range.");

        // A failed upload releases only its staged range; the displayed allocation remains live.
        allocator.Free(replacementOffset, 32);
        if (!allocator.AllocatedRanges.Any(range => range.Key == oldOffset && range.Value == 32) ||
            allocator.Used != 32)
            throw new InvalidOperationException("A failed replacement must preserve the old GPU range.");

        if (!allocator.TryAllocate(32, out replacementOffset) || replacementOffset == oldOffset)
            throw new InvalidOperationException("A replacement could not be staged again.");
        // Commit frees the previous allocation only after the replacement is ready.
        allocator.Free(oldOffset, 32);
        if (!allocator.AllocatedRanges.Any(range => range.Key == replacementOffset && range.Value == 32) ||
            allocator.Used != 32)
            throw new InvalidOperationException("A successful replacement did not retain only the new GPU range.");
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
