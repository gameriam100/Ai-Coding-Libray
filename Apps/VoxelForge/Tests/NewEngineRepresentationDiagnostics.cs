using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Native;

internal static class NewEngineRepresentationDiagnostics
{
    public static void RunAll()
    {
        ModelToChunkTransition();
        EditReachIsFinite();
        StalePreparationIsRejected();
        ReturnTransitionIsReversible();
        PolicyRejectsInfiniteRanges();
    }

    private static void ModelToChunkTransition()
    {
        var world = new VoxelWorldStore();
        var manager = new RegionRepresentationManager();
        WorldRegionCoordinate region = new(0, 0, 0);
        Check(manager.GetState(region) == RegionRepresentationState.ModelOnly, "New regions must start model-only.");
        Check(manager.IsModelVisible(region) && !manager.AreChunksVisible(region), "Model-only ownership is incorrect.");
        Check(!manager.CanEdit(region, 1).Allowed, "A visible model-only region accepted an edit.");

        Check(manager.UpdateDistance(region, 24, world.GetRegionRevision(region)) is null, "A distant region started chunk conversion too early.");
        RepresentationWorkRequest? request = manager.UpdateDistance(region, 20, world.GetRegionRevision(region));
        Check(request is { Kind: RepresentationWorkKind.PrepareChunks }, "Approaching region did not start chunk preparation.");
        Check(manager.GetState(region) == RegionRepresentationState.PreparingChunks, "Region did not enter preparation state.");
        Check(manager.IsModelVisible(region) && !manager.AreChunksVisible(region), "Model was not retained while chunks prepared.");
        Check(!manager.CanEdit(region, 4).Allowed, "Preparing chunks accepted mining or placement.");

        Check(!manager.CompleteChunkPreparation(request.Value, true, false, world),
            "Chunk conversion completed without collision being ready.");
        world.SetVoxel(0, 0, 0, 1);
        Check(!manager.CompleteChunkPreparation(request.Value, true, true, world),
            "Chunk conversion accepted a stale source revision.");
        RepresentationWorkRequest replacement = manager.UpdateDistance(
            region, 20, world.GetRegionRevision(region))!.Value;
        Check(manager.CompleteChunkPreparation(replacement, true, true, world),
            "Ready chunks and collision failed to take ownership.");
        Check(manager.GetState(region) == RegionRepresentationState.EditableChunks, "Region did not become editable.");
        Check(!manager.IsModelVisible(region) && manager.AreChunksVisible(region), "Editable chunk ownership is incorrect.");
    }

    private static void EditReachIsFinite()
    {
        var manager = new RegionRepresentationManager();
        WorldRegionCoordinate region = new(1, 0, 0);
        var world = new VoxelWorldStore();
        RepresentationWorkRequest request = manager.UpdateDistance(region, 1, world.GetRegionRevision(region))!.Value;
        Check(manager.CompleteChunkPreparation(request, true, true, world), "Preparation failed in reach validation test.");

        Check(manager.CanEdit(region, 4).Allowed, "Exact maximum edit reach should be allowed.");
        Check(!manager.CanEdit(region, 4.001f).Allowed, "Edit beyond the hard reach was allowed.");
        Check(!manager.CanEdit(region, float.PositiveInfinity).Allowed, "Infinite edit reach was allowed.");
        Check(!manager.CanEdit(region, float.NaN).Allowed, "Invalid edit distance was allowed.");
        Check(!manager.CanEdit(region, -1).Allowed, "Negative edit distance was allowed.");
    }

    private static void StalePreparationIsRejected()
    {
        var world = new VoxelWorldStore();
        var manager = new RegionRepresentationManager();
        WorldRegionCoordinate region = new(-1, 0, 0);
        RepresentationWorkRequest first = manager.UpdateDistance(
            region, 5, world.GetRegionRevision(region))!.Value;
        world.SetVoxel(-16, 0, 0, 1);
        RepresentationWorkRequest replacement = manager.UpdateDistance(
            region, 5, world.GetRegionRevision(region))!.Value;

        Check(first.Token != replacement.Token, "Source revision change did not replace the preparation token.");
        Check(!manager.CompleteChunkPreparation(first, true, true, world),
            "An obsolete chunk-preparation result was accepted.");
        Check(manager.CompleteChunkPreparation(replacement, true, true, world),
            "Current chunk-preparation result was rejected.");
    }

    private static void ReturnTransitionIsReversible()
    {
        var world = new VoxelWorldStore();
        var manager = new RegionRepresentationManager();
        WorldRegionCoordinate region = new(0, 1, 0);
        world.SetVoxel(0, 32, 0, 2);
        RepresentationWorkRequest prepare = manager.UpdateDistance(
            region, 5, world.GetRegionRevision(region))!.Value;
        Check(manager.CompleteChunkPreparation(prepare, true, true, world), "Could not prepare test region.");

        long sourceRevision = world.GetRegionRevision(region);
        Check(manager.UpdateDistance(region, 30, sourceRevision) is null, "Region crossed the return threshold too early.");
        RepresentationWorkRequest buildModel = manager.UpdateDistance(region, 36.1f, sourceRevision)!.Value;
        Check(buildModel.Kind == RepresentationWorkKind.BuildModel, "Moving away did not schedule model regeneration.");
        Check(manager.GetState(region) == RegionRepresentationState.ReturningToModel,
            "Region did not enter return transition.");
        Check(manager.AreChunksVisible(region) && !manager.IsModelVisible(region),
            "Editable chunks were not retained while the replacement model built.");
        Check(!manager.CanEdit(region, 2).Allowed, "Region accepted edits during return-to-model transition.");
        WorldRegionSnapshot staleModel = world.CaptureRegionSnapshot(region);
        world.SetVoxel(1, 32, 0, 3);
        Check(!manager.CompleteModelBuild(buildModel, true, staleModel, world), "A stale model build was accepted.");

        long currentRevision = world.GetRegionRevision(region);
        RepresentationWorkRequest cancel = manager.UpdateDistance(region, 20, currentRevision)!.Value;
        Check(cancel.Kind == RepresentationWorkKind.CancelModelBuild, "Approach did not cancel far model conversion.");
        Check(manager.GetState(region) == RegionRepresentationState.EditableChunks,
            "Region did not return to editable chunks after the player approached.");
        Check(manager.CompleteChunkPreparation(prepare, true, true, world) == false,
            "A previous preparation request was reused after later transitions.");

        RepresentationWorkRequest rebuild = manager.UpdateDistance(
            region, 36.1f, world.GetRegionRevision(region))!.Value;
        WorldRegionSnapshot currentModel = world.CaptureRegionSnapshot(region);
        Check(manager.CompleteModelBuild(rebuild, true, currentModel, world), "Current far model failed to take ownership.");
        Check(manager.GetState(region) == RegionRepresentationState.ModelOnly,
            "Completed region did not become model-only.");
    }

    private static void PolicyRejectsInfiniteRanges()
    {
        bool threw = false;
        try { _ = new RepresentationPolicy(float.PositiveInfinity, 20, 36); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw, "Representation policy accepted an infinite edit range.");

        threw = false;
        try { _ = new RepresentationPolicy(5, 20, 36); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw, "Representation policy allowed the hard four-block range to be increased.");

        threw = false;
        try { _ = new RepresentationPolicy(4, 20, 20); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw, "Representation policy accepted a missing hysteresis band.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
