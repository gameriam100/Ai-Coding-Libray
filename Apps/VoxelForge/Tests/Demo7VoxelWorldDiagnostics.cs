using System;
using System.Numerics;

namespace VoxelForge.Native;

internal static class Demo7VoxelWorldDiagnostics
{
    public static void RunAll()
    {
        VerifyDemoWorldAndGpuLayout();
        VerifyRayPlacementAndRemoval();
        VerifyDefaultEditorCameraCanEditWorld();
        VerifyEmptyRegionSummaries();
    }

    private static void VerifyDemoWorldAndGpuLayout()
    {
        var world = new Demo7VoxelWorld();
        Require(world.SolidCount > 0, "Demo 7 starter terrain must contain voxels.");

        Require(world.TryGetGpuSnapshot(0, out Demo7VoxelGpuSnapshot? snapshot) && snapshot is not null,
            "The initial Demo 7 world snapshot must be available.");
        Require(snapshot!.PackedOccupancy.Length == (Demo7VoxelWorld.Width / 4) *
                (Demo7VoxelWorld.Height / 4) * (Demo7VoxelWorld.Depth / 8) * 4,
            "Packed occupancy dimensions do not match RGBA32UI texture layout.");
        Require(snapshot.BrickOccupancy.Length ==
                (Demo7VoxelWorld.Width / 8) * (Demo7VoxelWorld.Height / 8) * (Demo7VoxelWorld.Depth / 8),
            "8-cubed occupancy summary dimensions are incorrect.");
        Require(snapshot.LargeOccupancy.Length ==
                (Demo7VoxelWorld.Width / 64) * (Demo7VoxelWorld.Height / 64) * (Demo7VoxelWorld.Depth / 64),
            "64-cubed occupancy summary dimensions are incorrect.");
        Require(snapshot.Materials.Length ==
                Demo7VoxelWorld.Width * Demo7VoxelWorld.Height * Demo7VoxelWorld.Depth,
            "Demo 7 material volume dimensions are incorrect.");

        Demo7VoxelRay downwardRay = new(
            new Vector3(64.5f, 63.5f, 64.5f), -Vector3.UnitY);
        Require(world.TryRaycast(downwardRay, 64f, out Demo7VoxelHit hit),
            "A vertical ray from above the starter terrain must hit a voxel.");
        Require(hit.Material != Demo7VoxelMaterials.Empty && hit.Normal.Y > 0.5f,
            "The terrain ray must return a solid material and upward-facing hit normal.");

        int packedWidth = Demo7VoxelWorld.Width / 4;
        int packedHeight = Demo7VoxelWorld.Height / 4;
        int packedTexel = hit.X / 4 + packedWidth *
            (hit.Y / 4 + packedHeight * (hit.Z / 8));
        int packedIndex = packedTexel * 4 + (hit.X & 3);
        uint bit = 1u << ((hit.Y & 3) + ((hit.Z & 7) << 2));
        Require((snapshot.PackedOccupancy[packedIndex] & bit) != 0,
            "CPU ray selection and packed GPU occupancy must address the same voxel bit.");
        int materialIndex = hit.X + Demo7VoxelWorld.Width *
            (hit.Y + Demo7VoxelWorld.Height * hit.Z);
        Require(snapshot.Materials[materialIndex] == hit.Material,
            "CPU material lookup and GPU 3D texture layout must address the same voxel.");

        Require(!world.TryGetGpuSnapshot(snapshot.Revision, out _),
            "An unchanged world revision must not request another full GPU upload.");
    }

    private static void VerifyRayPlacementAndRemoval()
    {
        var world = new Demo7VoxelWorld();
        var ray = new Demo7VoxelRay(new Vector3(64.5f, 63.5f, 64.5f), -Vector3.UnitY);
        int initialCount = world.SolidCount;
        Require(world.TryRaycast(ray, 64f, out Demo7VoxelHit baseHit),
            "Block editing needs an initial terrain hit.");

        Require(world.TryApplyEdit(ray, place: true, Demo7VoxelMaterials.Wood, 64f,
                out Demo7VoxelEditResult placement) && placement.Placed,
            "Demo 7 must place a selected material adjacent to the hit face.");
        Require(placement.X == baseHit.X && placement.Y == baseHit.Y + 1 && placement.Z == baseHit.Z,
            "Placement must use the hit face normal and target the adjacent voxel.");
        Require(world.GetMaterial(placement.X, placement.Y, placement.Z) == Demo7VoxelMaterials.Wood,
            "Placed material must become authoritative world data.");
        Require(world.SolidCount == initialCount + 1,
            "A successful placement must increase the occupied voxel count exactly once.");

        Require(world.TryApplyEdit(ray, place: false, Demo7VoxelMaterials.Empty, 64f,
                out Demo7VoxelEditResult removal) && !removal.Placed,
            "Demo 7 must remove the voxel hit by the same camera ray.");
        Require(removal.X == placement.X && removal.Y == placement.Y && removal.Z == placement.Z,
            "Removal must target the same voxel that the ray selected.");
        Require(world.GetMaterial(removal.X, removal.Y, removal.Z) == Demo7VoxelMaterials.Empty,
            "Removed material must become empty in the authoritative world.");
        Require(world.SolidCount == initialCount,
            "A place/remove round trip must restore the original occupied voxel count.");

        Require(world.TryGetGpuSnapshot(1, out Demo7VoxelGpuSnapshot? changed) && changed is not null &&
                changed.Revision == 3,
            "Edits must publish a new GPU snapshot revision.");
    }

    private static void VerifyDefaultEditorCameraCanEditWorld()
    {
        var world = new Demo7VoxelWorld();
        const double yaw = 0.78;
        const double pitch = 0.42;
        const double distance = 82.0;
        const double focusX = Demo7VoxelWorld.Width * 0.5;
        const double focusY = 12.0;
        const double focusZ = Demo7VoxelWorld.Depth * 0.5;
        double cosinePitch = Math.Cos(pitch);

        var cameraPosition = new Vector3(
            (float)(focusX + distance * Math.Sin(yaw) * cosinePitch),
            (float)(focusY + distance * Math.Sin(pitch)),
            (float)(focusZ + distance * Math.Cos(yaw) * cosinePitch));
        var focus = new Vector3((float)focusX, (float)focusY, (float)focusZ);
        var ray = new Demo7VoxelRay(cameraPosition, Vector3.Normalize(focus - cameraPosition));

        Require(world.TryRaycast(ray, 192f, out Demo7VoxelHit hit),
            "The default Demo 7 orbit camera center ray must hit the starter terrain.");
        int initialCount = world.SolidCount;

        Require(world.TryApplyEdit(ray, place: true, Demo7VoxelMaterials.Wood, 192f,
                out Demo7VoxelEditResult placement) && placement.Placed,
            "The default Demo 7 camera ray must place a block on the targeted terrain face.");
        Require(world.GetMaterial(placement.X, placement.Y, placement.Z) == Demo7VoxelMaterials.Wood,
            "Default-camera placement must update the authoritative voxel world.");

        Require(world.TryApplyEdit(ray, place: false, Demo7VoxelMaterials.Empty, 192f,
                out Demo7VoxelEditResult removal) && !removal.Placed,
            "The default Demo 7 camera ray must remove the block it just placed.");
        Require(removal.X == placement.X && removal.Y == placement.Y && removal.Z == placement.Z,
            "Default-camera removal must target the newly placed voxel.");
        Require(world.SolidCount == initialCount && hit.Material != Demo7VoxelMaterials.Empty,
            "Default-camera placement/removal must preserve the starter world's occupied count.");
    }

    private static void VerifyEmptyRegionSummaries()
    {
        var world = new Demo7VoxelWorld();
        var ray = new Demo7VoxelRay(new Vector3(-2f, 63.5f, -2f),
            Vector3.Normalize(new Vector3(1f, -0.08f, 1f)));
        Require(!world.TryRaycast(ray, 20f, out _),
            "A ray outside the world bounds must not report a voxel hit.");
        Require(!world.TryApplyEdit(ray, place: true, Demo7VoxelMaterials.Stone, 20f, out _),
            "Placing without a valid ray hit must leave the world unchanged.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
