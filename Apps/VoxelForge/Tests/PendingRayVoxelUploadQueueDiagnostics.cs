namespace VoxelForge.Native;

internal static class PendingRayVoxelUploadQueueDiagnostics
{
    private readonly record struct Payload(int Bytes, string Value);

    public static void RunAll()
    {
        VerifyLatestValueCoalescing();
        VerifyRemovalAndClearInvalidation();
        VerifyByteAndCountBudgets();
        VerifyOversizedPayloadProgress();
        VerifyFailedUploadCanBeRequeued();
    }

    private static void VerifyLatestValueCoalescing()
    {
        var queue = new PendingRayVoxelUploadQueue<Payload>();
        var key = (X: 2, Y: -1, Z: 4);
        queue.SetLatest(key, new Payload(100, "old"));
        queue.SetLatest(key, new Payload(120, "new"));
        Require(queue.GetTotalBytes(static payload => payload.Bytes) == 120,
            "Pending upload telemetry must count only the newest coalesced payload.");

        var scratch = new KeyValuePair<(int X, int Y, int Z), Payload>[2];
        int count = queue.DrainTo(scratch, 2, 1024,
            static payload => payload.Bytes, allowSingleOversizedFallback: true, out long bytes);

        Require(queue.Count == 0 && count == 1 && bytes == 120,
            "A retry queue must coalesce each chunk to one latest payload.");
        Require(scratch[0].Key == key && scratch[0].Value.Value == "new",
            "A newer ray payload must replace the older payload for the same chunk.");
    }

    private static void VerifyRemovalAndClearInvalidation()
    {
        var queue = new PendingRayVoxelUploadQueue<Payload>();
        var first = (X: 0, Y: 1, Z: 2);
        var second = (X: 3, Y: 4, Z: 5);
        queue.SetLatest(first, new Payload(10, "first"));
        queue.SetLatest(second, new Payload(20, "second"));
        Require(queue.Remove(first) && !queue.Remove(first),
            "Removing a pending chunk retry must invalidate exactly one queued payload.");
        Require(queue.Count == 1, "Removing one key must preserve unrelated chunk retries.");

        queue.Clear();
        Require(queue.Count == 0, "Clearing chunks must invalidate every pending ray retry.");
        queue.SetLatest(first, new Payload(10, "after-clear"));
        queue.Clear();
        Require(queue.Count == 0, "A subsequent clear must also remove newly queued retries.");
    }

    private static void VerifyByteAndCountBudgets()
    {
        var queue = new PendingRayVoxelUploadQueue<Payload>();
        queue.SetLatest((0, 0, 0), new Payload(40, "a"));
        queue.SetLatest((1, 0, 0), new Payload(50, "b"));
        queue.SetLatest((2, 0, 0), new Payload(60, "c"));
        var scratch = new KeyValuePair<(int X, int Y, int Z), Payload>[2];

        int count = queue.DrainTo(scratch, maximumCount: 1, byteBudget: 100,
            static payload => payload.Bytes, allowSingleOversizedFallback: false, out long bytes);
        Require(count == 1 && bytes <= 100 && queue.Count == 2,
            "The retry queue must respect the per-frame item limit.");

        long totalSelectedBytes = bytes;
        count = queue.DrainTo(scratch, maximumCount: 2, byteBudget: 100,
            static payload => payload.Bytes, allowSingleOversizedFallback: false, out bytes);
        Require(count == 1 && bytes <= 100 && queue.Count == 1,
            "A byte budget must leave payloads that do not fit queued for a later frame.");
        totalSelectedBytes += bytes;

        count = queue.DrainTo(scratch, maximumCount: 2, byteBudget: 100,
            static payload => payload.Bytes, allowSingleOversizedFallback: false, out bytes);
        Require(count == 1 && bytes <= 100 && queue.Count == 0,
            "The deferred payload must become uploadable when the next frame drains the queue.");
        totalSelectedBytes += bytes;
        Require(totalSelectedBytes == 150,
            "Budgeted retries must not lose or duplicate any queued payload bytes.");
    }

    private static void VerifyOversizedPayloadProgress()
    {
        var queue = new PendingRayVoxelUploadQueue<Payload>();
        queue.SetLatest((5, 0, 0), new Payload(256, "large"));
        var scratch = new KeyValuePair<(int X, int Y, int Z), Payload>[1];

        int count = queue.DrainTo(scratch, maximumCount: 1, byteBudget: 32,
            static payload => payload.Bytes, allowSingleOversizedFallback: false, out _);
        Require(count == 0 && queue.Count == 1,
            "An oversized payload must remain pending when fallback is disabled.");

        count = queue.DrainTo(scratch, maximumCount: 1, byteBudget: 32,
            static payload => payload.Bytes, allowSingleOversizedFallback: true, out long bytes);
        Require(count == 1 && bytes == 256 && scratch[0].Value.Value == "large" && queue.Count == 0,
            "An isolated oversized payload must be allowed to progress instead of starving forever.");
    }

    private static void VerifyFailedUploadCanBeRequeued()
    {
        var queue = new PendingRayVoxelUploadQueue<Payload>();
        var key = (X: -2, Y: 1, Z: 8);
        queue.SetLatest(key, new Payload(64, "retry-1"));
        var scratch = new KeyValuePair<(int X, int Y, int Z), Payload>[1];

        int count = queue.DrainTo(scratch, 1, 64,
            static payload => payload.Bytes, allowSingleOversizedFallback: true, out _);
        Require(count == 1 && queue.Count == 0,
            "A selected payload must leave the pending queue before upload is attempted.");

        // A budget refusal re-adds only the payload, not the already committed base mesh.
        queue.SetLatest(key, new Payload(64, "retry-1"));
        queue.SetLatest(key, new Payload(80, "retry-2"));
        count = queue.DrainTo(scratch, 1, 80,
            static payload => payload.Bytes, allowSingleOversizedFallback: true, out long bytes);
        Require(count == 1 && bytes == 80 && scratch[0].Value.Value == "retry-2",
            "A repeated budget refusal must preserve only the newest retry payload.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
