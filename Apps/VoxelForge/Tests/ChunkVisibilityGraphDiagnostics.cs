namespace VoxelForge.Native;

[RegressionSuite]
internal static class ChunkVisibilityGraphDiagnostics
{
    public static void RunAll()
    {
        VerifyConnectivity();
        VerifyWalls();
        VerifyOutsideCameraAndRevision();
        VerifyConservativeAgainstSightLines();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static ushort Connectivity(Func<int, int, int, bool> solid)
    {
        var opaque = new bool[4096];
        for (int z = 0; z < 16; z++)
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++) opaque[x + 16 * (y + 16 * z)] = solid(x, y, z);
        return ChunkVisibilityGraph.ComputeConnectivity(opaque);
    }

    private static void VerifyConnectivity()
    {
        int bits = 0;
        for (int a = 0; a < 6; a++)
            for (int b = a + 1; b < 6; b++) bits |= 1 << ChunkVisibilityGraph.PairBit(a, b);
        Check(bits == ChunkVisibilityGraph.AllConnected, "The 15 pairs need distinct bits.");
        Check(Connectivity((_, _, _) => false) == ChunkVisibilityGraph.AllConnected, "Air connects everything.");
        Check(Connectivity((_, _, _) => true) == 0, "Solid connects nothing.");

        ushort wall = Connectivity((x, _, _) => x == 7); // splits -X from +X
        Check(!ChunkVisibilityGraph.Connects(wall, 0, 1) && ChunkVisibilityGraph.Connects(wall, 0, 2) &&
            ChunkVisibilityGraph.Connects(wall, 1, 2) && ChunkVisibilityGraph.Connects(wall, 2, 3), "Wall connectivity.");

        ushort tunnel = Connectivity((x, y, z) => !(y == 5 && z == 5));
        Check(tunnel == 1 << ChunkVisibilityGraph.PairBit(0, 1), "A tunnel connects only its ends.");
        Check(Connectivity((x, y, z) => !(x is > 3 and < 9 && y == 5 && z == 5)) == 0, "A sealed cave connects nothing.");
    }

    private static void VerifyWalls()
    {
        var graph = new ChunkVisibilityGraph();
        var min = (-3, -1, -1);
        var max = (3, 1, 1);
        // A solid plane of chunks at x = 1.
        for (int y = -1; y <= 1; y++)
            for (int z = -1; z <= 1; z++) graph.Set((1, y, z), 0);
        graph.Update((0, 0, 0), min, max);
        Check(graph.IsVisible(1, 0, 0) && graph.IsVisible(-3, 1, 1), "The wall itself and open space are visible.");
        Check(!graph.IsVisible(2, 0, 0) && !graph.IsVisible(3, 1, -1), "Chunks behind the wall are hidden.");
        Check(graph.IsVisible(100, 0, 0), "Outside the box is unknown.");
        graph.Set((1, 1, 1), ChunkVisibilityGraph.AllConnected);
        Check(graph.Update((0, 0, 0), min, max) && graph.IsVisible(2, 1, 1), "A hole reveals what is behind.");
    }

    private static void VerifyOutsideCameraAndRevision()
    {
        var graph = new ChunkVisibilityGraph();
        var min = (0, 0, 0);
        var max = (3, 3, 3);
        for (int x = 0; x < 4; x++)
            for (int z = 0; z < 4; z++) graph.Set((x, 2, z), 0); // solid floor
        long revision = graph.Revision;
        graph.Set((0, 2, 0), 0);
        graph.Set((9, 9, 9), ChunkVisibilityGraph.AllConnected);
        Check(graph.Revision == revision, "Unchanged connectivity must not bump the revision.");
        Check(graph.Update((1, 10, 1), min, max), "First update computes.");
        Check(graph.IsVisible(1, 3, 1) && graph.IsVisible(1, 2, 1), "Top layers are visible from above.");
        Check(!graph.IsVisible(1, 1, 1) && !graph.IsVisible(1, 0, 3), "Below the floor is hidden from above.");
        Check(!graph.Update((1, 10, 1), min, max), "Nothing changed, nothing recomputed.");
        graph.Remove((1, 2, 1));
        Check(graph.Update((1, 10, 1), min, max) && graph.IsVisible(1, 1, 1), "Removing a chunk opens it.");
        Check(graph.Update((1, 10, 1), min, max, enabled: false) && graph.IsVisible(3, 0, 3), "Disabled shows all.");
    }

    // Any chunk crossed by a straight line from the camera before it meets a solid chunk must be visible.
    private static void VerifyConservativeAgainstSightLines()
    {
        var random = new Random(3);
        for (int world = 0; world < 100; world++)
        {
            var graph = new ChunkVisibilityGraph();
            var solid = new HashSet<(int, int, int)>();
            for (int i = 0; i < 80; i++)
            {
                var chunk = (random.Next(6), random.Next(6), random.Next(6));
                solid.Add(chunk);
                graph.Set(chunk, 0);
            }
            bool outside = world % 2 == 1;
            double cx = outside ? -4 + random.NextDouble() * 14 : random.NextDouble() * 6;
            double cy = outside ? 7 + random.NextDouble() * 3 : random.NextDouble() * 6;
            double cz = outside ? -4 + random.NextDouble() * 14 : random.NextDouble() * 6;
            var camera = ((int)Math.Floor(cx), (int)Math.Floor(cy), (int)Math.Floor(cz));
            if (solid.Contains(camera)) continue;
            graph.Update(camera, (0, 0, 0), (5, 5, 5));
            for (int ray = 0; ray < 200; ray++)
            {
                double dx = random.NextDouble() * 6 - cx, dy = random.NextDouble() * 6 - cy, dz = random.NextDouble() * 6 - cz;
                // Exact walk: visit every chunk the line passes through, in order.
                int x = camera.Item1, y = camera.Item2, z = camera.Item3;
                double tx = ((dx > 0 ? x + 1 : x) - cx) / dx, ty = ((dy > 0 ? y + 1 : y) - cy) / dy;
                double tz = ((dz > 0 ? z + 1 : z) - cz) / dz;
                for (int step = 0; step < 60; step++)
                {
                    if ((uint)x < 6 && (uint)y < 6 && (uint)z < 6)
                    {
                        Check(graph.IsVisible(x, y, z), $"Visible chunk ({x},{y},{z}) was culled in world {world}.");
                        if (solid.Contains((x, y, z))) break;
                    }
                    if (tx < ty && tx < tz) { x += Math.Sign(dx); tx += Math.Abs(1 / dx); }
                    else if (ty < tz) { y += Math.Sign(dy); ty += Math.Abs(1 / dy); }
                    else { z += Math.Sign(dz); tz += Math.Abs(1 / dz); }
                }
            }
        }
    }
}
