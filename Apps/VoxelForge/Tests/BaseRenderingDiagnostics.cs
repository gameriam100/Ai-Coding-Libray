namespace VoxelForge.Native;

[RegressionSuite]
internal static class BaseRenderingDiagnostics
{
    public static void RunAll()
    {
        AtlasSharesAndGrows();
        AtlasEditsAndFallsBack();
        AtlasDroppedFarPictureIsReported();
        AtlasUpdatesAreStaged();
        PaddedLightAgreesAcrossChunks();
        VisibilityBounds();
        ThinWallDoesNotLeak();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Base rendering: " + message);
    }

    private static byte[] Tile(byte value) => Enumerable.Repeat(value, 1024).ToArray();

    private static AtlasBlockTextures Block(string id, byte top, byte bottom, byte side, string? fallback = null) =>
        new(id, fallback, Tile(top), Tile(bottom), Tile(side));

    private static void AtlasSharesAndGrows()
    {
        var atlas = new AtlasLayoutRegistry();
        var bases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var blocks = new List<AtlasBlockTextures> { Block("a", 1, 2, 3), Block("b", 4, 4, 4), Block("copy", 1, 2, 3) };
        Require(!atlas.Update(blocks, 2048, bases), "first placement moved a block");
        Require(bases["a"] == 0 && bases["b"] == 3 && bases["copy"] == 0, "identical triples not shared");
        Require(atlas.LayerCount == 6, "layer count");
        // Flipped top/bottom is a different triple.
        blocks.Add(Block("flip", 2, 1, 3));
        Require(!atlas.Update(blocks, 2048, bases), "adding moved a block");
        Require(bases["a"] == 0 && bases["b"] == 3 && bases["flip"] == 6, "append changed earlier bases");
        List<byte[]> layers = atlas.Layers();
        Require(layers.Count == 9 && layers[0][0] == 1 && layers[1][0] == 2 && layers[2][0] == 3 && layers[6][0] == 2,
            "layer order");
    }

    private static void AtlasEditsAndFallsBack()
    {
        var atlas = new AtlasLayoutRegistry();
        var bases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var blocks = new List<AtlasBlockTextures> { Block("a", 1, 1, 1), Block("b", 2, 2, 2) };
        atlas.Update(blocks, 6, bases);
        blocks[1] = Block("b", 9, 9, 9);
        Require(!atlas.Update(blocks, 6, bases) && bases["b"] == 3, "sole user edit should stay in place");
        Require(atlas.Layers()[3][0] == 9, "edited pixels not placed");
        blocks.Add(Block("same", 9, 9, 9));
        atlas.Update(blocks, 6, bases);
        blocks[1] = Block("b", 1, 1, 1);
        Require(atlas.Update(blocks, 6, bases) && bases["b"] == 0 && bases["same"] == 3,
            "shared slot must not be overwritten");
        blocks.Add(Block("over", 7, 7, 7, fallback: "same"));
        atlas.Update(blocks, 6, bases);
        Require(bases["over"] == 3 && atlas.LayerCount == 6, "full atlas must use the fallback layers");
        blocks.RemoveAll(b => b.Id == "same");
        atlas.Update(blocks, 6, bases);
        Require(bases["over"] == 3 && atlas.Layers()[3][0] == 7, "freed slot not reused");
    }

    private static void AtlasDroppedFarPictureIsReported()
    {
        var atlas = new AtlasLayoutRegistry();
        var bases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        AtlasBlockTextures a = Block("a", 1, 1, 1);
        AtlasBlockTextures far = Block("a" + FarShapePicture.IdSuffix, 2, 2, 2) with { Optional = true };
        atlas.Update(new[] { a, far }, 6, bases);
        // Another block takes the picture's slot in the same call.
        var next = new[] { a, Block("b", 3, 3, 3) };
        Require(atlas.Update(next, 6, bases) && bases["b"] == 3, "reused far picture slot not reported");
        Require(!atlas.Update(next, 6, bases), "dropped far picture reported twice");
        // Dropped now, slot refilled only by a later call.
        atlas.Update(new[] { a, far }, 6, bases);
        Require(atlas.Update(new[] { a }, 6, bases), "freed far picture slot not reported");
    }

    private static void AtlasUpdatesAreStaged()
    {
        var atlas = new AtlasLayoutRegistry();
        var bases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var original = new[] { Block("stone", 1, 2, 3), Block("dirt", 4, 5, 6) };
        atlas.Update(original, 2048, bases);

        AtlasLayoutRegistry staged = atlas.Clone();
        var stagedBases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var edited = new[]
        {
            Block("stone", 9, 8, 7),
            Block("dirt", 4, 5, 6),
            Block("sand", 10, 11, 12)
        };
        staged.Update(edited, 2048, stagedBases);

        Require(atlas.Layers()[0][0] == 1, "staging mutated the live atlas pixels");
        Require(bases["stone"] == 0 && !bases.ContainsKey("sand"), "staging mutated live layer assignments");
        Require(staged.Layers()[0][0] == 9 && stagedBases.ContainsKey("sand"),
            "staged atlas did not contain its replacement layout");

        atlas = staged;
        bases = stagedBases;
        Require(atlas.Layers()[0][0] == 9 && bases.ContainsKey("sand"),
            "successful staging could not be committed");
    }

    private static void PaddedLightAgreesAcrossChunks()
    {
        // A roofed tunnel along +X whose only opening is at world x = 13, so chunk 1
        // (x 16..31) cannot see the opening inside its own one-cell halo.
        static bool Solid(int x, int y, int z) => !(y == 5 && z == 5 && x >= 13) ;
        static bool Sky(int x, int y, int z) => y == 6 && z == 5 && x == 13 || y >= 7;
        static byte[] Volume(int chunkX)
        {
            const int pad = 7, edge = ChunkLightVolume.Edge + 2 * pad;
            var occupancy = new byte[edge * edge * edge];
            var sun = new byte[occupancy.Length];
            var queue = new Queue<(int X, int Y, int Z)>();
            int ox = chunkX * 16 - 1 - pad, o = -1 - pad;
            for (int z = 0; z < edge; z++)
            for (int y = 0; y < edge; y++)
            for (int x = 0; x < edge; x++)
            {
                int wx = ox + x, wy = o + y, wz = o + z, i = x + edge * (y + edge * z);
                if (Sky(wx, wy, wz)) { sun[i] = 7; queue.Enqueue((x, y, z)); }
                else occupancy[i] = (byte)(Solid(wx, wy, wz) ? 1 : 0);
            }
            while (queue.TryDequeue(out var c))
            {
                int level = sun[c.X + edge * (c.Y + edge * c.Z)] - 1;
                if (level <= 0) continue;
                foreach (var (dx, dy, dz) in new[] { (1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1) })
                {
                    int x = c.X + dx, y = c.Y + dy, z = c.Z + dz;
                    if ((uint)x >= edge || (uint)y >= edge || (uint)z >= edge) continue;
                    int i = x + edge * (y + edge * z);
                    if (occupancy[i] != 0 || sun[i] != 0) continue;
                    sun[i] = (byte)level;
                    queue.Enqueue((x, y, z));
                }
            }
            return ChunkLightVolume.Build(occupancy, sun, default, 0.7f, pad)!;
        }

        byte[] left = Volume(0), right = Volume(1);
        for (int z = 0; z < 18; z++)
        for (int y = 0; y < 18; y++)
        for (int shared = 0; shared < 2; shared++)
        {
            int a = (16 + shared + 18 * (y + 18 * z)) * 2, b = (shared + 18 * (y + 18 * z)) * 2;
            Require(left[a] == right[b] && left[a + 1] == right[b + 1], $"light seam at y={y} z={z}");
        }
        Require(right[(1 + 18 * (6 + 18 * 6)) * 2] > 0, "light from beyond the halo did not arrive");
    }

    private static void ThinWallDoesNotLeak()
    {
        const int edge = ChunkLightVolume.Edge;
        var occupancy = new byte[ChunkLightVolume.CellCount];
        var sun = new byte[occupancy.Length];
        for (int i = 0; i < occupancy.Length; i++)
        {
            int x = i % edge;
            if (x == 8) occupancy[i] = 1;
            else if (x < 8) sun[i] = 7;
        }
        byte[] texels = ChunkLightVolume.Build(occupancy, sun, default)!;
        Require(texels[(8 + edge * (5 + edge * 5)) * 2] == 0, "daylight leaks through a one-block wall");
    }

    private static void VisibilityBounds()
    {
        var graph = new ChunkVisibilityGraph();
        Require(!graph.TryGetBounds(out _, out _), "empty graph has bounds");
        graph.Set((2, -1, 3), 0);
        graph.Set((-4, 5, 0), 0);
        Require(graph.TryGetBounds(out var min, out var max) && min == (-4, -1, 0) && max == (2, 5, 3), "bounds");
    }
}
