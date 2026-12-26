namespace VoxelForge.Native;

[RegressionSuite]
internal static class EditRulesDiagnostics
{
    private const double Width = 0.6, Height = 1.8, EyeHeight = 1.62;
    private static readonly BrushSpec One = new(1, "Cube", false, "", false, false);
    private static readonly EditMaterial Stone = new("stone", false);

    public static void RunAll()
    {
        PlayerCellsAreLeftOut();
        OccupiedAndOutsideCellsAreLeftOut();
        PaintAndBreakKeepTheirOwnCells();
        BrushMirrorAndCustomShapes();
        ReachAndTheLockedPlane();
        TheHitFaceIsTheTraversalFace();
        LookingSteeplyNeverRolls();
        NothingIsDrawnAtTheEye();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeWorld : IEditWorld
    {
        public readonly Dictionary<Cell, string> Blocks = new();
        public readonly HashSet<Cell> Small = new();
        public bool InBounds(Cell cell) => cell.Y is >= 0 and < 64;
        public bool IsSolid(Cell cell) => Blocks.ContainsKey(cell);
        public string? BlockId(Cell cell) => Blocks.GetValueOrDefault(cell);
        public bool HasSmallBlocks(Cell cell) => Small.Contains(cell);
    }

    private static PlayerVolume Player(double x, double y, double z) =>
        PlayerVolume.At(x, y, z, Width, Height, EyeHeight);

    private static void PlayerCellsAreLeftOut()
    {
        PlayerVolume standing = Player(0.5, 1.62, 0.5);
        Check(standing.Touches(new Cell(0, 0, 0)) && standing.Touches(new Cell(0, 1, 0)), "Feet and head cells must count.");
        Check(!standing.Touches(new Cell(0, 2, 0)) && !standing.Touches(new Cell(1, 0, 0)) &&
              !standing.Touches(new Cell(0, -1, 0)), "Cells that only border the player must not count.");
        PlayerVolume atWall = Player(2.7, 1.62, 0.5);
        Check(atWall.Touches(new Cell(2, 1, 0)) && !atWall.Touches(new Cell(3, 1, 0)) && !atWall.Touches(new Cell(1, 1, 0)),
            "A player flush against a wall touches only its own column.");
        Check(standing.Cells().Count() == 2, "A centred player stands in two cells.");
        Check(Player(1.0, 1.62, 1.0).Cells().Count() == 8, "A player on a corner stands in eight cells.");
        // In the air the cell below is free: jump and look down builds a pillar.
        Check(!Player(0.5, 2.65, 0.5).Touches(new Cell(0, 0, 0)), "The cell under a jumping player is free.");
        Check(standing.TouchesMicro(8, 8, 8) && !standing.TouchesMicro(16, 8, 8), "Microvoxel test is off.");

        var world = new FakeWorld();
        var brush = One with { Size = 3 };
        EditResult result = EditRules.Resolve(EditRules.Brush(new Cell(0, 1, 0), brush), EditKind.Place, Stone, world, standing);
        Check(result.Cells.Count == 25 && !result.Cells.Contains(new Cell(0, 0, 0)) &&
              !result.Cells.Contains(new Cell(0, 1, 0)), $"Brush around the player kept {result.Cells.Count} cells.");
        Check(result.Refusal == EditRefusal.Player, "The player is the reason.");
        EditResult feet = EditRules.Resolve([new Cell(0, 0, 0)], EditKind.Place, Stone, world, standing);
        Check(feet.Cells.Count == 0 && EditRules.Word(feet.Refusal) == "Blocked", "Own feet: nothing to place.");
        Check(EditRules.Resolve([new Cell(0, 0, 0)], EditKind.Place, Stone, world, null).Cells.Count == 1,
            "Without a body (no-clip, orbit) the cell is free.");
    }

    private static void OccupiedAndOutsideCellsAreLeftOut()
    {
        var world = new FakeWorld();
        world.Blocks[new Cell(5, 0, 0)] = "stone";
        EditResult result = EditRules.Resolve(EditRules.Brush(new Cell(5, 0, 0), One with { Size = 3 }),
            EditKind.Place, Stone, world, null);
        Check(result.Cells.Count == 17 && !result.Cells.Contains(new Cell(5, 0, 0)) &&
              result.Cells.All(cell => cell.Y >= 0), $"Occupied or out of bounds cells stayed: {result.Cells.Count}.");
        Check(EditRules.Word(EditRules.Resolve([new Cell(5, 0, 0)], EditKind.Place, Stone, world, null).Refusal) == "Occupied",
            "Occupied word.");
        Check(EditRules.Word(EditRules.Resolve([new Cell(0, -1, 0)], EditKind.Place, Stone, world, null).Refusal) == "Outside",
            "Outside word.");
    }

    private static void PaintAndBreakKeepTheirOwnCells()
    {
        var world = new FakeWorld();
        world.Blocks[new Cell(0, 0, 0)] = "stone";
        world.Blocks[new Cell(1, 0, 0)] = "sand";
        Cell[] cells = [new(0, 0, 0), new(1, 0, 0), new(2, 0, 0)];
        EditResult paint = EditRules.Resolve(cells, EditKind.Paint, Stone, world, null);
        Check(paint.Cells.SetEquals([new Cell(1, 0, 0)]) && EditRules.Word(paint.Refusal) is null,
            "Paint changes only other blocks.");
        Check(EditRules.Resolve(cells, EditKind.Paint, new EditMaterial("slab", true), world, null).Cells.Count == 0,
            "3D blocks cannot paint.");
        EditResult broken = EditRules.Resolve(cells, EditKind.Break, Stone, world, Player(0.5, 1.62, 0.5));
        Check(broken.Cells.SetEquals([new Cell(0, 0, 0), new Cell(1, 0, 0)]),
            "Breaking takes every block, also one the player touches.");

        world.Small.Add(new Cell(9, 0, 0));
        Check(EditRules.BreaksSmallBlocks(new Cell(9, 0, 0), One, world), "Small blocks break when no full block is there.");
        world.Blocks[new Cell(8, 0, 0)] = "stone";
        Check(!EditRules.BreaksSmallBlocks(new Cell(9, 0, 0), One with { Size = 3 }, world),
            "A brush that holds a full block leaves small blocks alone.");
        Check(EditRules.Resolve([new Cell(9, 0, 0)], EditKind.Place, new EditMaterial("slab", true), world, null)
            .Refusal == EditRefusal.Occupied, "A 3D block needs a cell without small blocks.");
    }

    private static void BrushMirrorAndCustomShapes()
    {
        var shape = new EditMaterial("slab", true);
        BrushSpec three = One with { Size = 3 };
        Check(EditRules.Candidates(default, EditKind.Place, shape, three).Count() == 1, "A 3D block fills one cell.");
        Check(EditRules.Candidates(default, EditKind.Break, shape, three).Count() == 27, "Breaking uses the brush.");
        Check(EditRules.Candidates(default, EditKind.Place, shape,
            new BrushSpec(3, "Cube", true, "y", false, false)).Count() == 9, "Drawing lays the brush flat.");
        Check(EditRules.Brush(default, One with { Size = 16 }).Distinct().Count() == 4096, "Largest brush.");
        var cone = new BrushSpec(5, "Cone", false, "", false, false);
        var mirrored = EditRules.Brush(default, cone with { MirrorY = true }).ToHashSet();
        Check(mirrored.Count > EditRules.Brush(default, cone).Distinct().Count() &&
              mirrored.All(cell => mirrored.Contains(cell with { Y = -cell.Y })), "Mirror must be symmetric.");
    }

    private static void ReachAndTheLockedPlane()
    {
        Check(EditRules.WithinReach(new Cell(6, 1, 0), 0.5, 1.62, 0.5, 6), "Near face at 5.5 is within 6.");
        Check(!EditRules.WithinReach(new Cell(7, 1, 0), 0.5, 1.62, 0.5, 6), "Near face at 6.5 is beyond 6.");

        // Wall whose face is x = 3: the layer in front of it is x = 2, and aiming up goes up.
        Check(EditRules.TryProjectOnPlane(0.5, 1.62, 0.5, 2.5, -1.2, 0, 0, 3.0, 2, 6, out Cell low) && low == new Cell(2, 0, 0),
            "Low aim on the wall.");
        Check(EditRules.TryProjectOnPlane(0.5, 1.62, 0.5, 2.5, 1.9, -2.0, 0, 3.0, 2, 6, out Cell high) && high == new Cell(2, 3, -2),
            "Both directions of the wall follow the aim.");
        // Floor face near the horizon: far beyond reach.
        Check(!EditRules.TryProjectOnPlane(0.5, 1.62, 0.5, 0, -0.012, -1, 1, 0.0, 0, 6, out _), "Horizon is out of reach.");
        Check(EditRules.TryProjectOnPlane(0.5, 1.62, 0.5, 0, -0.6, -1, 1, 0.0, 0, 6, out Cell near) && near == new Cell(0, 0, -3),
            "Near floor aim.");
        Check(!EditRules.TryProjectOnPlane(0.5, 1.62, 0.5, -1, 0, 0, 0, 3.0, 2, 6, out _), "A plane behind the eye is no target.");
    }

    private static void TheHitFaceIsTheTraversalFace()
    {
        // A hit close to an edge of a top face stays the top face.
        Check(EditRules.HitFace(0, 1, 0, 0.7, -0.7, 0) == (0, 1, 0), "The traversal face wins.");
        Check(EditRules.HitFace(0, 0, 0, 0.2, -0.9, 0.3) == (0, 1, 0), "Inside a cell: face against the ray.");
        Check(EditRules.HitFace(0, 0, 0, -0.9, 0.1, 0.3) == (1, 0, 0), "Inside a cell: side face.");
        // Only an exact edge is a tie, and the steeper ray axis takes it.
        Check(BuildInteractionRules.ResolveRayBoundaryNormal(true, true, false, 0.8, -0.6, 0) == (-1, 0, 0),
            "Exact edge tie-break.");
    }

    private static void LookingSteeplyNeverRolls()
    {
        for (double yaw = -3.0; yaw <= 3.0; yaw += 0.75)
        foreach (double pitch in new[] { -1.56, -1.5, -1.41, -1.39, 0, 1.39, 1.41, 1.5, 1.56 })
        {
            double cp = Math.Cos(pitch);
            double lx = -Math.Sin(yaw) * cp, ly = Math.Sin(pitch), lz = -Math.Cos(yaw) * cp;
            (double ux, double uy, double uz) = CameraRules.StableUp(ly, yaw);
            double along = ux * lx + uy * ly + uz * lz;
            double sx = ux - lx * along, sy = uy - ly * along, sz = uz - lz * along;
            // The same for the true up direction.
            double tx = -lx * ly, ty = 1 - ly * ly, tz = -lz * ly;
            double dot = (sx * tx + sy * ty + sz * tz) /
                Math.Sqrt((sx * sx + sy * sy + sz * sz) * (tx * tx + ty * ty + tz * tz));
            Check(dot > 0.999999, $"View rolls at pitch {pitch}, yaw {yaw}: {dot:0.###}.");
        }
    }

    private static void NothingIsDrawnAtTheEye()
    {
        static float[] Triangle(float x0, float y0, float z0, float x1, float y1, float z1, float x2, float y2, float z2) =>
            [x0, y0, z0, 0, 0, 0, 1, x1, y1, z1, 0, 0, 0, 1, x2, y2, z2, 0, 0, 0, 1];
        float[] far = Triangle(1, 0, 0, 2, 0, 0, 2, 1, 0);
        float[] near = Triangle(0.1f, 0, 0, 1, 0, 0, 1, 1, 0);
        // All corners far away, but the face passes right by the eye.
        float[] across = Triangle(-9, 0.1f, -9, 9, 0.1f, -9, 0, 0.1f, 9);
        Check(ReferenceEquals(PreviewNearFilter.Apply(far, 0, 0, 0, 0.3), far), "Far geometry is passed through.");
        float[] mixed = [.. near, .. far, .. across, .. far];
        float[] kept = PreviewNearFilter.Apply(mixed, 0, 0, 0, 0.3);
        Check(kept.AsSpan().SequenceEqual([.. far, .. far]), $"Near triangles stayed: {kept.Length / 21} left.");
    }
}
