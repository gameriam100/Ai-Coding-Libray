namespace VoxelForge.Native;

[RegressionSuite]
internal static class ChunkRayPayloadStressDiagnostics
{
    private readonly record struct Placement(int X, int Y, int Z, RayShapeData Shape, ushort LayerBase);

    public static void RunAll()
    {
        RandomizedChunkPayloadsPreserveEveryShapeCell();
        ChunkBoundaryCellsRemainAddressable();
        RepeatedShapesAreDeduplicatedWithoutChangingCells();
        OverwrittenAndStopCellsDoNotLeakUnusedShapes();
    }

    private static void RandomizedChunkPayloadsPreserveEveryShapeCell()
    {
        var random = new Random(0x5A17);
        for (int iteration = 0; iteration < 120; iteration++)
        {
            var builder = new RayChunkVolume.Builder();
            var placements = new Dictionary<(int X, int Y, int Z), Placement>();
            var occupiedCells = new HashSet<int>();
            int count = random.Next(12, 48);
            for (int i = 0; i < count; i++)
            {
                int x, y, z, index;
                do
                {
                    x = random.Next(16); y = random.Next(16); z = random.Next(16);
                    index = x + 16 * (y + 16 * z);
                } while (!occupiedCells.Add(index));

                bool[] occupancy = RandomShape(random);
                RayShapeData shape = RayShapeData.FromOccupancy(occupancy)!;
                ushort layerBase = (ushort)random.Next(0, 12000);
                builder.SetShape(x, y, z, shape, layerBase);
                placements[(x, y, z)] = new Placement(x, y, z, shape, layerBase);
            }

            RayChunkVolume volume = builder.Build() ??
                throw new InvalidOperationException($"Iteration {iteration}: nonempty ray source produced no volume.");
            VerifyEncodedCells(volume, placements, iteration);
            VerifyProxyCoverage(volume, placements, iteration);
        }
    }

    private static bool[] RandomShape(Random random)
    {
        var occupancy = new bool[RayShapeData.VoxelCount];
        int filled = random.Next(1, 140);
        for (int i = 0; i < filled; i++)
            occupancy[random.Next(occupancy.Length)] = true;
        return occupancy;
    }

    private static void VerifyEncodedCells(
        RayChunkVolume volume,
        Dictionary<(int X, int Y, int Z), Placement> placements,
        int iteration)
    {
        ulong expectedCoarseMask = 0;
        foreach (Placement placement in placements.Values)
        {
            int index = placement.X + 16 * (placement.Y + 16 * placement.Z);
            uint encoded = volume.Cells[index];
            int shapeIndex = (int)(encoded & 0xFFFF) - 1;
            Check(shapeIndex >= 0 && shapeIndex < volume.Shapes.Length,
                $"Iteration {iteration}: placement lost its shape index.");
            Check((ushort)(encoded >> 16) == placement.LayerBase,
                $"Iteration {iteration}: placement lost its material layer base.");
            Check(volume.Shapes[shapeIndex].ContentKey == placement.Shape.ContentKey,
                $"Iteration {iteration}: placement resolved to the wrong shape payload.");
            expectedCoarseMask |= 1UL << ((placement.X >> 2) +
                4 * ((placement.Y >> 2) + 4 * (placement.Z >> 2)));
        }

        ulong actualMask = 0;
        for (int index = 0; index < volume.Cells.Length; index++)
        {
            uint cell = volume.Cells[index];
            if (cell == 0) continue;
            int x = index & 15, y = (index >> 4) & 15, z = index >> 8;
            actualMask |= 1UL << ((x >> 2) + 4 * ((y >> 2) + 4 * (z >> 2)));
        }
        Check(actualMask == expectedCoarseMask && volume.CoarseMask == expectedCoarseMask,
            $"Iteration {iteration}: coarse occupancy mask diverged from chunk cells.");
    }

    private static void VerifyProxyCoverage(
        RayChunkVolume volume,
        Dictionary<(int X, int Y, int Z), Placement> placements,
        int iteration)
    {
        for (int i = 0; i < volume.Boxes.Length; i++)
        for (int j = i + 1; j < volume.Boxes.Length; j++)
            Check(!volume.Boxes[i].Box.Overlaps(volume.Boxes[j].Box),
                $"Iteration {iteration}: ray proxy boxes overlap.");

        foreach (Placement placement in placements.Values)
        {
            RayChunkVolume.Bounds[] proxies = volume.Boxes
                .Where(proxy => !proxy.IsSealed &&
                    proxy.Box.MinX >= placement.X * 16 && proxy.Box.MaxX <= (placement.X + 1) * 16 ||
                    !proxy.IsSealed && proxy.Box.MinY >= placement.Y * 16 && proxy.Box.MaxY <= (placement.Y + 1) * 16)
                .Select(proxy => proxy.Box).ToArray();
            for (int y = 0; y < 16; y++)
            for (int z = 0; z < 16; z++)
            for (int x = 0; x < 16; x++)
            {
                if (!placement.Shape.IsOccupied(x, y, z)) continue;
                int px = placement.X * 16 + x;
                int py = placement.Y * 16 + y;
                int pz = placement.Z * 16 + z;
                bool covered = volume.Boxes.Any(proxy => !proxy.IsSealed &&
                    px >= proxy.Box.MinX && px < proxy.Box.MaxX &&
                    py >= proxy.Box.MinY && py < proxy.Box.MaxY &&
                    pz >= proxy.Box.MinZ && pz < proxy.Box.MaxZ);
                Check(covered,
                    $"Iteration {iteration}: occupied voxel ({px},{py},{pz}) has no drawable proxy.");
            }
            _ = proxies;
        }
    }

    private static void ChunkBoundaryCellsRemainAddressable()
    {
        var builder = new RayChunkVolume.Builder();
        var full = new bool[RayShapeData.VoxelCount];
        full[0] = true;
        RayShapeData shape = RayShapeData.FromOccupancy(full)!;
        var cells = new[]
        {
            (0, 0, 0), (15, 0, 0), (0, 15, 0), (0, 0, 15),
            (15, 15, 0), (15, 0, 15), (0, 15, 15), (15, 15, 15)
        };
        foreach (var (x, y, z) in cells)
            builder.SetShape(x, y, z, shape, (ushort)(x + y * 16 + z * 256));
        RayChunkVolume volume = builder.Build()!;
        foreach (var (x, y, z) in cells)
        {
            uint cell = volume.Cells[x + 16 * (y + 16 * z)];
            Check(cell != 0 && (cell & 0xFFFF) > 0 && (cell >> 16) == (uint)(x + y * 16 + z * 256),
                $"Chunk boundary cell ({x},{y},{z}) was not preserved.");
        }
    }

    private static void RepeatedShapesAreDeduplicatedWithoutChangingCells()
    {
        var builder = new RayChunkVolume.Builder();
        var occupancy = new bool[RayShapeData.VoxelCount];
        occupancy[0] = true;
        occupancy[RayShapeData.VoxelCount - 1] = true;
        RayShapeData shape = RayShapeData.FromOccupancy(occupancy)!;
        for (int z = 0; z < 16; z++)
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
            builder.SetShape(x, y, z, shape, 3);
        RayChunkVolume volume = builder.Build()!;
        Check(volume.Shapes.Length == 1,
            "Repeated equal shapes must share one ray shape payload.");
        Check(volume.Cells.Count(cell => (cell & 0xFFFF) != 0) == RayChunkVolume.CellCount,
            "Repeated shape cells were lost during shape deduplication.");
    }

    private static void OverwrittenAndStopCellsDoNotLeakUnusedShapes()
    {
        var builder = new RayChunkVolume.Builder();
        var first = new bool[RayShapeData.VoxelCount];
        var second = new bool[RayShapeData.VoxelCount];
        first[0] = true;
        second[RayShapeData.VoxelCount - 1] = true;
        RayShapeData a = RayShapeData.FromOccupancy(first)!;
        RayShapeData b = RayShapeData.FromOccupancy(second)!;
        builder.SetShape(1, 1, 1, a, 1);
        builder.SetShape(1, 1, 1, b, 2);
        builder.SetStop(2, 2, 2);
        RayChunkVolume volume = builder.Build()!;
        Check(volume.Shapes.Length == 1 && volume.Shapes[0].ContentKey == b.ContentKey,
            "Overwritten and stop-only shape entries must not remain in the uploaded shape table.");
        Check(volume.Cells[1 + 16 * (1 + 16 * 1)] != 0 &&
            volume.Cells[2 + 16 * (2 + 16 * 2)] == RayChunkVolume.StopMarker,
            "Overwritten shape or stop-marker cell encoding changed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
