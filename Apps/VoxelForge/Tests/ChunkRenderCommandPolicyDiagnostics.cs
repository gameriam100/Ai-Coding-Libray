namespace VoxelForge.Native;

[RegressionSuite]
internal static class ChunkRenderCommandPolicyDiagnostics
{
    public static void RunAll()
    {
        SetThenRemoveCancelsPendingUpload();
        RemoveThenSetReplacesPendingRemoval();
        RepeatedUpdatesKeepLatestMesh();
        CancelUploadDoesNotCancelRemoval();
        ClearRemovesAllPendingCommands();
        CommandsForDifferentChunksRemainIndependent();
        RandomizedCommandsMatchLastCommandWinsReference();
    }

    private static void SetThenRemoveCancelsPendingUpload()
    {
        var uploads = new Dictionary<string, string>();
        var removals = new HashSet<string>();
        ChunkRenderCommandPolicy.SetMesh(uploads, removals, "chunk-a", "mesh-1");
        Check(ChunkRenderCommandPolicy.Remove(uploads, removals, "chunk-a"),
            "The first removal must be queued.");
        Check(uploads.Count == 0 && removals.SetEquals(["chunk-a"]),
            "A removal after a mesh update must cancel the pending upload.");
    }

    private static void RemoveThenSetReplacesPendingRemoval()
    {
        var uploads = new Dictionary<string, string>();
        var removals = new HashSet<string>();
        ChunkRenderCommandPolicy.Remove(uploads, removals, "chunk-a");
        ChunkRenderCommandPolicy.SetMesh(uploads, removals, "chunk-a", "mesh-new");
        Check(removals.Count == 0 && uploads.TryGetValue("chunk-a", out string? mesh) && mesh == "mesh-new",
            "A later mesh update must cancel an earlier removal and become the pending command.");
    }

    private static void RepeatedUpdatesKeepLatestMesh()
    {
        var uploads = new Dictionary<string, string>();
        var removals = new HashSet<string>();
        for (int version = 0; version < 100; version++)
            ChunkRenderCommandPolicy.SetMesh(uploads, removals, "chunk-a", $"mesh-{version}");
        Check(uploads.Count == 1 && uploads["chunk-a"] == "mesh-99",
            "Repeated uploads for one chunk must coalesce to the latest mesh.");
    }

    private static void CancelUploadDoesNotCancelRemoval()
    {
        var uploads = new Dictionary<string, string>();
        var removals = new HashSet<string>();
        ChunkRenderCommandPolicy.SetMesh(uploads, removals, "chunk-a", "mesh");
        ChunkRenderCommandPolicy.CancelUpload(uploads, "chunk-a");
        Check(uploads.Count == 0 && removals.Count == 0,
            "Cancel upload removes only a pending upload.");
        ChunkRenderCommandPolicy.Remove(uploads, removals, "chunk-a");
        ChunkRenderCommandPolicy.CancelUpload(uploads, "chunk-a");
        Check(removals.Contains("chunk-a"),
            "Cancel upload must not cancel an independently queued removal.");
    }

    private static void ClearRemovesAllPendingCommands()
    {
        var uploads = new Dictionary<string, string> { ["a"] = "mesh-a", ["b"] = "mesh-b" };
        var removals = new HashSet<string> { "c", "d" };
        ChunkRenderCommandPolicy.Clear(uploads, removals);
        Check(uploads.Count == 0 && removals.Count == 0,
            "A clear command must remove all individual pending commands.");
    }

    private static void CommandsForDifferentChunksRemainIndependent()
    {
        var uploads = new Dictionary<(int X, int Y, int Z), string>();
        var removals = new HashSet<(int X, int Y, int Z)>();
        var a = (-1, 0, 2);
        var b = (0, 0, 2);
        ChunkRenderCommandPolicy.SetMesh(uploads, removals, a, "a1");
        ChunkRenderCommandPolicy.SetMesh(uploads, removals, b, "b1");
        ChunkRenderCommandPolicy.Remove(uploads, removals, a);
        Check(!uploads.ContainsKey(a) && uploads[b] == "b1" && removals.Contains(a),
            "Removing one chunk must not affect another chunk's pending mesh.");
    }

    private static void RandomizedCommandsMatchLastCommandWinsReference()
    {
        var uploads = new Dictionary<int, string>();
        var removals = new HashSet<int>();
        var reference = new Dictionary<int, (bool Remove, string? Mesh)>();
        var random = new Random(0xC0111DE);
        for (int i = 0; i < 20_000; i++)
        {
            int key = random.Next(-32, 33);
            switch (random.Next(4))
            {
                case 0:
                case 1:
                    string mesh = $"mesh-{i}";
                    ChunkRenderCommandPolicy.SetMesh(uploads, removals, key, mesh);
                    reference[key] = (false, mesh);
                    break;
                case 2:
                    ChunkRenderCommandPolicy.Remove(uploads, removals, key);
                    reference[key] = (true, null);
                    break;
                default:
                    ChunkRenderCommandPolicy.CancelUpload(uploads, key);
                    if (reference.TryGetValue(key, out var current) && !current.Remove)
                        reference.Remove(key);
                    break;
            }

            if (uploads.Any(pair => removals.Contains(pair.Key)))
                throw new InvalidOperationException($"Iteration {i}: one chunk had both upload and removal queued.");
            if (reference.Count != uploads.Count + removals.Count)
                throw new InvalidOperationException($"Iteration {i}: command buffer lost or duplicated a chunk command.");
            foreach ((int id, (bool remove, string? mesh)) in reference)
            {
                if (remove)
                    Check(removals.Contains(id) && !uploads.ContainsKey(id),
                        $"Iteration {i}: queued removal did not match reference state for {id}.");
                else
                    Check(uploads.TryGetValue(id, out string? actual) && actual == mesh && !removals.Contains(id),
                        $"Iteration {i}: queued upload did not match reference state for {id}.");
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
