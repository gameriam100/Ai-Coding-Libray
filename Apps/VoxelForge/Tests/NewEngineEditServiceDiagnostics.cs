using VoxelForge.Engine.Editing;
using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Native;

internal static class NewEngineEditServiceDiagnostics
{
    public static void RunAll()
    {
        ModelOnlyEditsAreRejected();
        FiniteReachIsEnforcedAtCommit();
        BatchValidationIsAtomic();
        ValidEditsCommitOnce();
    }

    private static void ModelOnlyEditsAreRejected()
    {
        var world = new VoxelWorldStore();
        var representations = new RegionRepresentationManager();
        var edits = new WorldEditService(world, representations);

        WorldEditResult result = edits.TryApply(new WorldEditCommand(0, 0, 0, VoxelCell.Solid(2), 1));
        Check(!result.Accepted && result.ChangeSet is null, "A model-only region accepted placement.");
        Check(world.GetVoxel(0, 0, 0) == 0 && world.WorldRevision == 0,
            "Rejected model-only edit changed the canonical world.");
    }

    private static void FiniteReachIsEnforcedAtCommit()
    {
        var world = new VoxelWorldStore();
        var representations = new RegionRepresentationManager();
        MakeEditable(world, representations, new WorldRegionCoordinate(0, 0, 0));
        var edits = new WorldEditService(world, representations);

        WorldEditResult tooFar = edits.TryApply(new WorldEditCommand(0, 0, 0, VoxelCell.Solid(3), 4.01f));
        Check(!tooFar.Accepted && world.WorldRevision == 0, "The edit service allowed placement beyond four blocks.");

        WorldEditResult atLimit = edits.TryApply(new WorldEditCommand(0, 0, 0, VoxelCell.Solid(3), 4f));
        Check(atLimit.Accepted && world.GetVoxel(0, 0, 0) == 3, "The four-block boundary was not inclusive.");
    }

    private static void BatchValidationIsAtomic()
    {
        var world = new VoxelWorldStore();
        var representations = new RegionRepresentationManager();
        MakeEditable(world, representations, new WorldRegionCoordinate(0, 0, 0));
        var edits = new WorldEditService(world, representations);

        WorldEditResult result = edits.TryApplyBatch(
        [
            new WorldEditCommand(0, 0, 0, VoxelCell.Solid(4), 1),
            new WorldEditCommand(32, 0, 0, VoxelCell.Solid(5), 1)
        ]);

        Check(!result.Accepted, "A multi-region edit was partially accepted when one region was model-only.");
        Check(world.WorldRevision == 0 && world.GetVoxel(0, 0, 0) == 0 && world.GetVoxel(32, 0, 0) == 0,
            "Rejected edit batch partially changed the world.");
    }

    private static void ValidEditsCommitOnce()
    {
        var world = new VoxelWorldStore();
        var representations = new RegionRepresentationManager();
        MakeEditable(world, representations, new WorldRegionCoordinate(0, 0, 0));
        var edits = new WorldEditService(world, representations);

        WorldEditResult result = edits.TryApplyBatch(
        [
            new WorldEditCommand(4, 8, 8, VoxelCell.Solid(6), 2),
            new WorldEditCommand(5, 8, 8, VoxelCell.Solid(7), 3),
            new WorldEditCommand(1, 8, 8, VoxelCell.Solid(6), 2),
            new WorldEditCommand(14, 8, 8, VoxelCell.Solid(7), 3)
        ]);

        Check(result.Accepted && result.ChangeSet is { Changed: true }, "Valid chunk edit batch did not commit.");
        Check(result.ChangeSet!.WorldRevision == 1, "Edit batch was not one world transaction.");
        Check(result.ChangeSet.ChangedChunks.Count == 1 && result.ChangeSet.ChangedRegions.Count == 1,
            "Edit batch did not coalesce chunk/region revision changes.");
        Check(world.GetVoxel(4, 8, 8) == 6 && world.GetVoxel(5, 8, 8) == 7,
            "Valid batch did not update the first voxel pair.");
        Check(world.GetVoxel(1, 8, 8) == 6 && world.GetVoxel(14, 8, 8) == 7,
            "Valid batch did not update the second voxel pair.");
    }

    private static void MakeEditable(VoxelWorldStore world, RegionRepresentationManager manager, WorldRegionCoordinate region)
    {
        RepresentationWorkRequest request = manager.UpdateDistance(
            region, 0, world.GetRegionRevision(region))!.Value;
        Check(manager.CompleteChunkPreparation(request, true, true, world), "Could not prepare editable region for test.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
