namespace VoxelForge.Native;

[RegressionSuite]
internal static class GpuSlotPoolDiagnostics
{
    public static void RunAll()
    {
        VerifyAllocator();
        VerifyRefCounts();
        VerifyAllOrNothing();
        VerifyFailedRayUploadRollback();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void VerifyAllocator()
    {
        var slots = new GpuSlotAllocator(3, reserved: 1);
        Check(slots.TryAllocate(out int a) && a == 1 && slots.TryAllocate(out int b) && b == 2, "Low slots first, 0 reserved.");
        Check(!slots.TryAllocate(out _), "Full pool must refuse.");
        slots.Free(1);
        slots.Grow(5);
        Check(slots.TryAllocate(out a) && a == 1 && slots.TryAllocate(out b) && b == 3, "Growth keeps freed slots first.");
        slots.Free(3);
        bool threw = false;
        try { slots.Free(3); } catch (InvalidOperationException) { threw = true; }
        Check(threw, "Double free must throw.");

        var grid = new GpuSlotGrid(14, 14, 18, 18, 18);
        Check(grid.Origin(0) == (0, 0, 0) && grid.Origin(15) == (18, 18, 0) && grid.Origin(197) == (18, 0, 18),
            "Slot grid origin mismatch.");
    }

    private static void VerifyRefCounts()
    {
        var pool = new GpuSlotPool<string>(2);
        Check(pool.TryAcquire("a", out int first, out bool isNew) && isNew, "First acquire is new.");
        Check(pool.TryAcquire("a", out int again, out isNew) && !isNew && again == first, "Same content shares a slot.");
        // Re-upload of a chunk: acquire the new set before releasing the old one.
        Span<int> slots = stackalloc int[2];
        var newKeys = new List<int>();
        Check(pool.TryAcquireAll(new[] { "a", "b" }, slots, newKeys) && newKeys.Count == 1 && newKeys[0] == 1 &&
            slots[0] == first, "Unchanged content must not be re-uploaded.");
        Check(!pool.Release("a") && !pool.Release("a") && pool.References("a") == 1, "Old references released.");
        Check(pool.Release("a") && !pool.TryGetSlot("a", out _) && pool.FreeCount == 1, "Last release frees the slot.");
        bool threw = false;
        try { pool.Release("a"); } catch (InvalidOperationException) { threw = true; }
        Check(threw, "Releasing an unheld key must throw.");
    }

    private static void VerifyFailedRayUploadRollback()
    {
        var pool = new GpuSlotPool<string>(3);
        Check(pool.TryAcquire("shared-shape", out _, out _), "A resident chunk holds a shared shape.");
        string[] replacementKeys = ["shared-shape", "new-shape-a", "new-shape-b"];
        var newKeys = new List<int>();
        var slots = new int[replacementKeys.Length];
        Check(pool.TryAcquireAll(replacementKeys, slots, newKeys) && newKeys.Count == 2,
            "Replacement acquires shared and new shape references before upload.");

        var freedSlots = new List<int>();
        pool.ReleaseAll(replacementKeys, freedSlots.Add);
        Check(pool.References("shared-shape") == 1,
            "Rollback must release the replacement's reference to a shape still used by the resident chunk.");
        Check(pool.References("new-shape-a") == 0 && pool.References("new-shape-b") == 0,
            "Rollback must remove all newly created shape references.");
        Check(freedSlots.Count == 2 && pool.UsedCount == 1 && pool.FreeCount == 2,
            "Rollback must free only the slots created by the failed replacement.");
    }

    private static void VerifyAllOrNothing()
    {
        var pool = new GpuSlotPool<string>(2);
        pool.TryAcquire("a", out _, out _);
        var newKeys = new List<int>();
        var slots = new int[4];
        Check(!pool.TryAcquireAll(new[] { "a", "b", "c" }, slots, newKeys), "Too many keys must fail.");
        Check(pool.References("a") == 1 && pool.UsedCount == 1 && newKeys.Count == 0, "Failure must change nothing.");
        Check(pool.CountMissing(new[] { "a", "b", "b", "c" }) == 2, "Missing keys are counted once.");
        pool.Grow(3);
        Check(pool.TryAcquireAll(new[] { "a", "b", "c", "b" }, slots, newKeys) && newKeys.Count == 2 &&
            slots[1] == slots[3] && pool.References("b") == 2, "Acquire after growth.");
    }
}
