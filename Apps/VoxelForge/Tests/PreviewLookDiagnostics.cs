namespace VoxelForge.Native;

[RegressionSuite]
internal static class PreviewLookDiagnostics
{
    private static readonly PreviewColor Black = new(0, 0, 0);
    /// <summary>A view along +x from the origin of one pixel per 0.001 units at depth 1.</summary>
    private static readonly PreviewView View = new(0, 0, 0, 1, 0, 0, 0.001);

    public static void RunAll()
    {
        BarsKeepTheirWidthOnScreen();
        AHugeBoxStaysCheap();
        OneOutlineAroundAGroup();
        TheGhostShowsTheTexture();
        FacesSeenFromBehindAreLeftOut();
        AimStaysOnASeam();
        AFaceThatFillsTheScreenIsFramed();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-4;

    private static void BarsKeepTheirWidthOnScreen()
    {
        Check(Near(PreviewMesh.Width(2, 0, 0, View), 0.006) && Near(PreviewMesh.Width(5, 0, 0, View), 0.015),
            "Three pixels at any depth.");
        Check(Near(PreviewMesh.Width(40, 0, 0, View), 0.12), "Still three pixels at 40 blocks.");
        Check(Near(PreviewMesh.Width(100, 0, 0, View), 0.12), "Never wider than 0.12 block.");
        Check(Near(PreviewMesh.Width(100, 0, 0, View, capped: false), 0.3), "The selection box stays three pixels.");
        Check(Near(PreviewMesh.Width(2, 0, 0, View, scale: 0.5f), 0.003), "The aimed block is thinner.");

        // A line that runs away from the eye is as wide at each end as that depth asks.
        float[] bar = PreviewMesh.Build([new PreviewEdge(2, 0, 0, 5, 0, 0, Black)], [], View);
        Check(bar.Length == 3 * 24 * 7, $"Three pieces of one block, got {bar.Length / 7} vertices.");
        float near = 0, far = 0;
        for (int i = 0; i < bar.Length; i += 7)
            if (bar[i] < 2.1f) near = Math.Max(near, Math.Abs(bar[i + 1])); else if (bar[i] > 4.9f) far = Math.Max(far, Math.Abs(bar[i + 1]));
        Check(Near(near, 0.003) && Near(far, 0.0075), $"Half widths {near} and {far}.");
    }

    private static void AHugeBoxStaysCheap()
    {
        PreviewEdge[] box = PreviewMesh.Box(0, 0, 0, 300, 100, 300, Black, capped: false);
        float[] far = PreviewMesh.Build(box, [], View with { EyeX = -200, EyeY = 150, EyeZ = 150 });
        float[] near = PreviewMesh.Build(box, [], View with { EyeX = -2, EyeY = 0, EyeZ = 0 });
        // One piece per block would be 67,200 vertices.
        Check(far.Length / 7 < 3000 && near.Length / 7 < 9000, $"Vertices: far {far.Length / 7}, near {near.Length / 7}.");

        // Close to the eye the pieces stay a block long: only what is at the eye gets removed there.
        for (int i = 0; i + 20 < near.Length; i += 21)
        {
            double nearest = 1e9, longest = 0;
            for (int a = i; a < i + 21; a += 7)
            {
                nearest = Math.Min(nearest, Math.Sqrt(Math.Pow(near[a] + 2, 2) + near[a + 1] * near[a + 1] + near[a + 2] * near[a + 2]));
                for (int b = i; b < i + 21; b += 7)
                    longest = Math.Max(longest, Math.Abs(near[a] - near[b]) + Math.Abs(near[a + 1] - near[b + 1]) + Math.Abs(near[a + 2] - near[b + 2]));
            }
            if (nearest < 4) Check(longest <= 1.6, $"A piece near the eye is {longest} long.");
        }
        // And the bar still runs from end to end.
        Check(near.Where((_, i) => i % 7 == 0).Max() > 300 - 1 && near.Where((_, i) => i % 7 == 0).Min() < 1, "Whole box.");
    }

    private static void OneOutlineAroundAGroup()
    {
        var one = new HashSet<Cell> { new(0, 0, 0) };
        Check(PreviewMesh.Outline(one, Black).Count == 12, "A cell has twelve edges.");
        var cube = new HashSet<Cell>();
        for (int x = 0; x < 16; x++)
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
            cube.Add(new Cell(x, y, z));
        List<PreviewEdge> edges = PreviewMesh.Outline(cube, Black);
        // Twelve sides of sixteen cells; nothing across the faces.
        Check(edges.Count == 12 * 16 && edges.All(e => (e.Ax is 0 or 16 ? 1 : 0) + (e.Ay is 0 or 16 ? 1 : 0) +
                (e.Az is 0 or 16 ? 1 : 0) >= 2),
            $"A 16 cube has one outline, got {edges.Count} lines.");
        var row = new HashSet<Cell> { new(0, 0, 0), new(2, 0, 0) };
        Check(PreviewMesh.Outline(row, Black).Count == 24, "Cells apart keep their own outlines.");
        List<PreviewEdge> micro = PreviewMesh.Outline(one, Black, size: 1f / 16f);
        Check(micro.All(e => Math.Max(e.Bx, Math.Max(e.By, e.Bz)) <= 1f / 16f), "Tiny cells use their size.");
        Check(micro.All(e => Near(e.Cap, 1.0 / 32)) && PreviewMesh.Outline(one, Black).All(e => Near(e.Cap, 0.12)),
            "Bars of tiny cells stay half a cell wide at most.");
    }

    private static PreviewColor Texel(int face, int material, int u, int v) => new(u / 16f, v / 16f, face / 8f);
    private static PreviewColor Flat(int face, int material) => new(1, 0, 0);

    private static void TheGhostShowsTheTexture()
    {
        var one = new HashSet<Cell> { new(3, 4, 5) };
        List<PreviewQuad> faces = PreviewGhost.Faces(one, BakedBlockShape.Cube, Texel, Flat);
        Check(faces.Count == 6 * 256, $"Six textured faces, got {faces.Count}.");
        Check(faces.All(f => f.Ax >= 2.99f && f.Cx <= 4.01f && f.Ay >= 3.99f && f.Cy <= 5.01f), "The ghost fills its cell.");

        // The faces between two cubes are not there; big groups turn flat.
        var two = new HashSet<Cell> { new(0, 0, 0), new(1, 0, 0) };
        Check(PreviewGhost.Faces(two, BakedBlockShape.Cube, Texel, Flat).Count == 10 * 256, "Inner faces are culled.");
        var brush = new HashSet<Cell>();
        for (int x = 0; x < 16; x++)
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
            brush.Add(new Cell(x, y, z));
        Check(PreviewGhost.Faces(brush, BakedBlockShape.Cube, Texel, Flat).Count == 6 * 256, "Brush 16 is one flat face per surface cell.");

        var voxels = new bool[4096];
        for (int x = 0; x < 16; x++)
        for (int y = 0; y < 8; y++)
        for (int z = 0; z < 16; z++)
            voxels[x + 16 * (z + 16 * y)] = true;
        List<PreviewQuad> slab = PreviewGhost.Faces(one, BakedBlockShape.For(voxels, null, null), Texel, Flat);
        Check(slab.Count > 0 && slab.All(f => Math.Max(f.Ay, f.Cy) <= 4.51f), "A slab's ghost is half a block high.");

        // Shaded as the placed block: 1.6 steps outside, inner lighting inside.
        float Red(List<PreviewQuad> list, int axis, int sign) => list.First(f => f.Axis == axis && f.Sign == sign).Color.R;
        List<PreviewQuad> cube = PreviewGhost.Faces(one, BakedBlockShape.Cube, (_, _, _, _) => Flat(0, 0), Flat);
        Check(Red(cube, 1, 1) == 1f && Math.Abs(Red(cube, 0, 1) - 0.726f) < 0.01f &&
              Math.Abs(Red(cube, 2, 1) - 0.589f) < 0.01f && Math.Abs(Red(cube, 1, -1) - 0.451f) < 0.01f,
            "Ghost faces are shaded like placed ones.");
        Check(Math.Abs(Red(PreviewGhost.Faces(one, BakedBlockShape.For(voxels, null, null), (_, _, _, _) => Flat(0, 0), Flat), 1, 1) - 0.983f) < 0.01f,
            "The top of a slab is an inner face.");
    }

    private static void FacesSeenFromBehindAreLeftOut()
    {
        List<PreviewQuad> faces = PreviewGhost.Faces(new HashSet<Cell> { new(2, 0, 0) },
            BakedBlockShape.Cube, Texel, Flat, flat: true);
        // From the origin only the -x side of this cell is seen (the eye is level with its floor).
        float[] seen = PreviewMesh.Build([], faces, View with { EyeY = 0.5, EyeZ = 0.5 });
        Check(seen.Length == 6 * 7 && Near(seen[0], 1.998), $"One face, got {seen.Length / 7} vertices.");
        float[] corner = PreviewMesh.Build([], faces, View with { EyeY = 3, EyeZ = 3 });
        Check(corner.Length == 18 * 7, "Three faces from a corner.");
    }

    private static void AimStaysOnASeam()
    {
        // Looking down on the top (y = 1) of the cell (0, 0, 0): u is z, v is x.
        static bool Keeps(double x, double newDistance = 1) => AimRules.KeepsFace(x, 2, 0.5, 0, -1, 0,
            1, 1, 1.0, 0, 0, 1.0, newDistance, 6, out _);
        Check(Keeps(1.02) && Keeps(-0.03), "A few percent past the border the old cell stays.");
        Check(!Keeps(1.06) && !Keeps(-0.06), "Clearly inside the next cell it changes.");
        Check(!Keeps(1.02, newDistance: 0.5), "Something nearer takes over at once.");
        Check(!AimRules.KeepsFace(0.5, 0, 0.5, 0, 1, 0, 1, 1, 1.0, 0, 0, 1.0, 9, 6, out _), "Not from behind.");
        Check(!AimRules.KeepsFace(0.5, 9, 0.5, 0, -1, 0, 1, 1, 1.0, 0, 0, 1.0, 9, 6, out _), "Not beyond reach.");
        Check(AimRules.KeepsFace(1.002 / 16, 2, 0.5 / 16, 0, -1, 0, 1, 1, 1.0 / 16, 0, 0, 1.0 / 16, 9, 6, out _) &&
              !AimRules.KeepsFace(1.1 / 16, 2, 0.5 / 16, 0, -1, 0, 1, 1, 1.0 / 16, 0, 0, 1.0 / 16, 9, 6, out _),
            "Tiny cells have a margin of their own size.");
    }

    private static void AFaceThatFillsTheScreenIsFramed()
    {
        // The face x = 3 of the cell (3, 1, 0), seen from 0.3 and from 2.5 blocks.
        const double wide = 0.77, high = 0.43;
        PreviewEdge[] close = PreviewMesh.CloseFaceFrame(View with { EyeX = 2.7, EyeY = 1.62, EyeZ = 0.5 },
            wide, high, new Cell(3, 1, 0), 0, -1, 3, 1.62, 0.5, Black);
        Check(close.Length == 4, "A frame shows the target.");
        Check(close.All(e => e.Ay is >= 1 and <= 2 && e.Az is >= 0 and <= 1 && e.Ax < 3), "The frame lies on the face.");
        foreach (PreviewEdge e in close)
        {
            // In sight and clear of the near filter's 0.3 blocks.
            double mx = (e.Ax + e.Bx) / 2 - 2.7, my = (e.Ay + e.By) / 2 - 1.62, mz = (e.Az + e.Bz) / 2 - 0.5;
            Check(Math.Abs(my) < mx * high && Math.Abs(mz) < mx * wide, "The frame is on screen.");
            Check(mx * mx + my * my + mz * mz > 0.301 * 0.301, "The frame is not at the eye.");
        }
        Check(PreviewMesh.CloseFaceFrame(View with { EyeX = 0.5, EyeY = 1.62, EyeZ = 0.5 },
            wide, high, new Cell(3, 1, 0), 0, -1, 3, 1.62, 0.5, Black).Length == 0, "Far away the outline is enough.");
    }
}
