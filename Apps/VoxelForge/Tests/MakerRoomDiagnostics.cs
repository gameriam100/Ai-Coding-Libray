namespace VoxelForge.Native;

/// <summary>Bulk edits in the 3D Maker stay inside its 16 wide room.</summary>
[RegressionSuite]
internal static class MakerRoomDiagnostics
{
    // What EditBounds gives while the Maker is open.
    private static readonly EditWorld Room = new(16, 15, Lowest: 0);

    public static void RunAll()
    {
        const string Stone = "stone";
        var blocks = new List<(Cell, string)>();
        for (int x = 0; x < 8; x++)
        for (int y = 0; y < 8; y++)
        for (int z = 0; z < 8; z++) blocks.Add((new Cell(x, y, z), Stone));
        // A page of microvoxels in one corner and a light in the other.
        var micro = new List<(Cell, string)> { (new Cell(7 * 16, 9 * 16, 7 * 16), Stone), (new Cell(0, 9 * 16, 0), Stone) };
        VoxelClip clip = VoxelClip.Capture(new Cell(0, 0, 0), new Cell(7, 9, 7), blocks, micro, [(new Cell(7, 7, 7), 5), (new Cell(1, 1, 1), 5)]);

        foreach (Cell origin in new[] { new Cell(12, 10, 12), new Cell(-3, -2, -3) })
        {
            var ops = new EditOps();
            ops.Clips.Add(new ClipStamp(clip, origin, clip.Palette.Select(id => (ushort)(id == Stone ? 1 : 0)).ToArray()));
            ops.Runs.Add((-1, 3, 0, 4, 1));
            ops.Runs.Add((16, 3, 0, 4, 1));
            var source = new EditSource();
            foreach (ColumnKey key in EditCompiler.Footprint(ops, Room)) source.Columns.Add(key, []);
            EditStep step = EditCompiler.Compile(source, ops, Room, int.MaxValue);

            int written = 0;
            foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) in step.Columns)
                foreach ((int index, RleVoxelRun[]? runs) in column)
                for (int y = 0; y < ColumnKey.Height; y++)
                {
                    if (RleRuns.TypeAt(runs, y) == 0) continue;
                    var cell = new Cell(key.ChunkX * 32 + index % 32, key.Section * ColumnKey.Height + y, key.ChunkZ * 32 + index / 32);
                    Require(Inside(cell), $"block outside the room at {cell}");
                    written++;
                }
            Require(written > 0, "The part inside the room is placed.");
            Require(step.Pages.Keys.All(Inside), "microvoxels outside the room");
            Require(step.Lights.Keys.All(Inside), "light outside the room");
        }

        Require(WorldLimits.TryClampOrigin(new Cell(14, -1, -5), 8, 8, 8, Room, out Cell low) && low == new Cell(8, 0, 0),
            "The ghost is moved into the room.");
        Require(!WorldLimits.TryClampOrigin(default, 17, 1, 1, Room, out _), "Wider than the room.");
        Require(!WorldLimits.TryClampOrigin(default, 1, 17, 1, Room, out _), "Taller than the room.");
        Console.WriteLine("PASS: bulk edits and the ghost stay inside the 3D Maker room.");
    }

    private static bool Inside(Cell c) => c.X is >= 0 and < 16 && c.Y is >= 0 and < 16 && c.Z is >= 0 and < 16;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
