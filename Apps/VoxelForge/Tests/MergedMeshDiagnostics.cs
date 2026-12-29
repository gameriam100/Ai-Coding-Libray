namespace VoxelForge.Native;

/// <summary>
/// Checks the merged meshers by rasterising their quads back into unit faces and
/// comparing them with a brute-force list of the faces that must be visible.
/// </summary>
[RegressionSuite]
internal static class MergedMeshDiagnostics
{
    private static readonly (int X, int Y, int Z)[] Steps =
        [(0, 1, 0), (0, -1, 0), (1, 0, 0), (-1, 0, 0), (0, 0, 1), (0, 0, -1)];

    public static void RunAll()
    {
        VerifyBinaryGreedyCoverage();
        VerifyBinaryGreedyMerges();
        VerifyBinaryGreedyParallelIsolation();
        VerifyCubeFaceVertices();
        VerifyBakedCoverage();
        VerifyFarRegion();
        VerifyLightVolume();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static (int, int, int) FaceCell(int face, int t, int u, int v) => face switch
    {
        0 or 1 => (u, t, v), 2 or 3 => (t, v, u), _ => (u, v, t)
    };

    private static void VerifyBinaryGreedyCoverage()
    {
        var random = new Random(7);
        foreach (int size in new[] { 16, 32 })
        foreach (int density in new[] { 5, 50, 95, 100 })
        foreach (bool cull in new[] { true, false })
        foreach (int max in new[] { 1, 16, 32 })
        {
            int p = size + 2;
            var materials = new ushort[size * size * size];
            var occupancy = new byte[p * p * p];
            for (int z = -1; z <= size; z++)
            for (int y = -1; y <= size; y++)
            for (int x = -1; x <= size; x++)
            {
                if (random.Next(100) >= density) continue;
                occupancy[x + 1 + p * (y + 1 + p * (z + 1))] = 1;
                // Some occluders are not drawn (full custom cubes).
                if ((uint)x < size && (uint)y < size && (uint)z < size && random.Next(10) != 0)
                    materials[x + size * (y + size * z)] = (ushort)(random.Next(4) == 0 ? 65535 : 1 + random.Next(2));
            }

            var expected = new Dictionary<(int, int, int, int), ushort>();
            for (int z = 0; z < size; z++)
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                ushort material = materials[x + size * (y + size * z)];
                if (material == 0) continue;
                for (int face = 0; face < 6; face++)
                {
                    (int dx, int dy, int dz) = Steps[face];
                    if (!cull || occupancy[x + dx + 1 + p * (y + dy + 1 + p * (z + dz + 1))] == 0)
                        expected.Add((face, x, y, z), material);
                }
            }

            var quads = new List<GreedyMeshQuad>();
            BinaryGreedyMesher.Mesh(size, materials, occupancy, quads, cull, max);
            foreach (GreedyMeshQuad q in quads)
            {
                Check(q.Width <= max && q.Height <= max, "A greedy quad exceeded the size limit.");
                int t = q.Face % 2 == 0 ? q.Plane - 1 : q.Plane;
                for (int v = q.V; v < q.V + q.Height; v++)
                for (int u = q.U; u < q.U + q.Width; u++)
                {
                    (int x, int y, int z) = FaceCell(q.Face, t, u, v);
                    Check(expected.Remove((q.Face, x, y, z), out ushort material) && material == q.Material,
                        "Greedy meshing drew a hidden, duplicate or wrong-material face.");
                }
            }
            Check(expected.Count == 0, "Greedy meshing lost visible faces.");
        }
    }

    private static void VerifyBinaryGreedyMerges()
    {
        foreach (int size in new[] { 16, 32 })
        {
            var materials = new ushort[size * size * size];
            Array.Fill(materials, (ushort)4);
            int p = size + 2;
            var occupancy = new byte[p * p * p];
            for (int z = 1; z <= size; z++)
            for (int y = 1; y <= size; y++)
            for (int x = 1; x <= size; x++) occupancy[x + p * (y + p * z)] = 1;
            var quads = new List<GreedyMeshQuad>();
            BinaryGreedyMesher.Mesh(size, materials, occupancy, quads);
            int perSide = (size + 15) / 16;
            Check(quads.Count == 6 * perSide * perSide, "A solid volume did not merge into maximal quads.");
        }
    }

    private static void VerifyBinaryGreedyParallelIsolation()
    {
        const int size = 32, padded = size + 2;
        var materials = new ushort[size * size * size];
        var occupancy = new byte[padded * padded * padded];
        for (int z = 0; z < size; z++)
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int index = x + size * (y + size * z);
            if (((x * 17 + y * 11 + z * 7) % 5) != 0)
                materials[index] = (ushort)(1 + (x + y + z) % 3);
            if (((x * 13 + y * 5 + z * 19) % 4) != 0)
                occupancy[x + 1 + padded * (y + 1 + padded * (z + 1))] = 1;
        }

        List<GreedyMeshQuad> Build()
        {
            var result = new List<GreedyMeshQuad>();
            BinaryGreedyMesher.Mesh(size, materials, occupancy, result, true, 16);
            return result;
        }

        GreedyMeshQuad[] expected = Build().ToArray();
        Parallel.For(0, 12, _ =>
        {
            GreedyMeshQuad[] actual = Build().ToArray();
            Check(actual.SequenceEqual(expected),
                "Concurrent greedy meshing shared or corrupted pooled scratch buffers.");
        });
    }

    private static void VerifyCubeFaceVertices()
    {
        var output = new List<PackedVoxelVertex>();
        var quads = new List<GreedyMeshQuad>();
        for (int face = 0; face < 6; face++)
            quads.Add(new GreedyMeshQuad((byte)face, 3, 1, 2, 4, 5, 10));
        CubeFaceVertices.Append(output, quads, 16, 0, 16);
        Check(output.Count == 24, "Every quad needs four vertices.");
        for (int face = 0; face < 6; face++)
        {
            var p = new (float X, float Y, float Z)[4];
            for (int i = 0; i < 4; i++)
            {
                PackedVoxelVertex v = output[face * 4 + i];
                p[i] = (PackedVoxelVertexBuilder.DecodePosition(v.X), PackedVoxelVertexBuilder.DecodePosition(v.Y),
                    PackedVoxelVertexBuilder.DecodePosition(v.Z));
                Check(v.Normal == face && v.Layer == 9 + (face < 2 ? face : 2) && v.Sunlight == 255 &&
                    v.AmbientOcclusion == 255 && v.Reserved == 0, "Cube face vertex payload is wrong.");
            }
            var a = new System.Numerics.Vector3(p[1].X - p[0].X, p[1].Y - p[0].Y, p[1].Z - p[0].Z);
            var b = new System.Numerics.Vector3(p[2].X - p[0].X, p[2].Y - p[0].Y, p[2].Z - p[0].Z);
            (int dx, int dy, int dz) = Steps[face];
            Check(System.Numerics.Vector3.Dot(System.Numerics.Vector3.Cross(a, b),
                new System.Numerics.Vector3(dx, dy, dz)) > 0, "Cube face winding is not counter-clockwise.");
        }
    }

    private static void VerifyBakedCoverage()
    {
        var random = new Random(11);
        for (int round = 0; round < 12; round++)
        {
            var shapes = new BakedBlockShape[4];
            for (int i = 0; i < shapes.Length; i++)
            {
                var voxels = new bool[4096];
                // Random boxes give long runs that cross the 64-bit row words.
                for (int box = 0; box < 1 + i * 3; box++)
                {
                    int x0 = random.Next(3) == 0 ? 0 : random.Next(16), y0 = random.Next(16), z0 = random.Next(16);
                    int x1 = random.Next(3) == 0 ? 16 : random.Next(x0, 16) + 1;
                    int y1 = random.Next(y0, 16) + 1, z1 = random.Next(z0, 16) + 1;
                    for (int y = y0; y < y1; y++)
                    for (int z = z0; z < z1; z++)
                    for (int x = x0; x < x1; x++) voxels[x + 16 * (z + 16 * y)] = true;
                }
                shapes[i] = BakedBlockShape.For(voxels, null, null);
            }

            var cells = new Dictionary<(int, int, int), (int Layer, BakedBlockShape Shape)>();
            for (int z = 0; z < 16; z++)
            for (int y = 0; y < 3; y++)
            for (int x = 0; x < 16; x++)
                if (round == 0 || random.Next(3) != 0)
                    cells.Add((x, y, z), round == 0
                        ? (0, BakedBlockShape.Cube)
                        : (3 * random.Next(2), shapes[random.Next(shapes.Length)]));
            BakedBlockShape? ShapeAt(int x, int y, int z) =>
                cells.TryGetValue((x, y, z), out var cell) ? cell.Shape : null;
            bool Solid(int x, int y, int z) => round != 0 && y == 3 && ((x + z) & 1) == 0;

            var expected = new HashSet<(int Face, int Slice, int U, int V, int Layer)>();
            foreach (var ((x, y, z), (layerBase, shape)) in cells)
            foreach (BakedQuad quad in shape.Quads)
            {
                if (!quad.OnEdge)
                {
                    // Interior faces are unmerged and dropped only for buried blocks.
                    if (BakedChunkMesher.IsBuried(new BakedPlacement(x, y, z, layerBase, shape, null), Solid, ShapeAt))
                        continue;
                    (int axis2, int cu, int cv) = quad.Face switch
                    {
                        0 or 1 => (y, x, z), 2 or 3 => (x, z, y), _ => (z, x, y)
                    };
                    for (int v = quad.V; v < quad.V + quad.Height; v++)
                    for (int u = quad.U; u < quad.U + quad.Width; u++)
                        expected.Add((quad.Face, axis2 * 16 + quad.Plane, cu * 16 + u, cv * 16 + v,
                            CubeFaceVertices.FaceLayer(layerBase, quad.Face)));
                    continue;
                }
                (int dx, int dy, int dz) = Steps[quad.Face];
                BakedBlockShape? neighbor = ShapeAt(x + dx, y + dy, z + dz);
                if (neighbor is null && Solid(x + dx, y + dy, z + dz)) continue;
                (int axis, int cellU, int cellV) = quad.Face switch
                {
                    0 or 1 => (y, x, z), 2 or 3 => (x, z, y), _ => (z, x, y)
                };
                for (int v = quad.V; v < quad.V + quad.Height; v++)
                for (int u = quad.U; u < quad.U + quad.Width; u++)
                    if (neighbor is null || (neighbor.EdgeRow(quad.Face ^ 1, v) & (1 << u)) == 0)
                        expected.Add((quad.Face, axis * 16 + quad.Plane, cellU * 16 + u, cellV * 16 + v,
                            CubeFaceVertices.FaceLayer(layerBase, quad.Face)));
            }

            var output = new List<PackedVoxelVertex>();
            BakedChunkMesher.Build(cells.Select(c => new BakedPlacement(c.Key.Item1, c.Key.Item2, c.Key.Item3,
                    c.Value.Layer, c.Value.Shape, null)).ToArray(), Solid, ShapeAt,
                static (_, _, _, _) => 7, true, 0, 0, 0, output, CancellationToken.None);
            for (int q = 0; q < output.Count; q += 4)
            {
                int face = output[q].Normal & 7;
                bool inner = (output[q].Normal & PackedVoxelVertexBuilder.InnerFace) != 0;
                bool simpleLighting = (output[q].Normal & PackedVoxelVertexBuilder.SimpleLightingFace) != 0;
                int minU = int.MaxValue, minV = int.MaxValue, maxU = 0, maxV = 0, slice = 0;
                for (int i = 0; i < 4; i++)
                {
                    PackedVoxelVertex vertex = output[q + i];
                    int x = (int)MathF.Round(PackedVoxelVertexBuilder.DecodePosition(vertex.X) * 16f);
                    int y = (int)MathF.Round(PackedVoxelVertexBuilder.DecodePosition(vertex.Y) * 16f);
                    int z = (int)MathF.Round(PackedVoxelVertexBuilder.DecodePosition(vertex.Z) * 16f);
                    (int s, int u, int v) = face switch { 0 or 1 => (y, x, z), 2 or 3 => (x, z, y), _ => (z, x, y) };
                    slice = s;
                    minU = Math.Min(minU, u); maxU = Math.Max(maxU, u);
                    minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
                }
                Check(inner == (slice % 16 != 0), "Exactly the faces inside a block are marked as inner.");
                Check(simpleLighting == !inner, "Exterior 3D-block faces use the separate simplified-light flag.");
                for (int v = minV; v < maxV; v++)
                for (int u = minU; u < maxU; u++)
                    Check(expected.Remove((face, slice, u, v, output[q].Layer)),
                        "Baked merging drew a hidden or duplicate microvoxel face.");
            }
            Check(expected.Count == 0, "Baked merging lost visible microvoxel faces.");
            if (round == 0)
                // 16 x 3 x 16 cubes: one top, one bottom and four sides.
                Check(output.Count == 6 * 4, "Baked merging did not join a full slab across row words.");
        }
    }

    private static void VerifyFarRegion()
    {
        var full = new ushort[4096];
        Array.Fill(full, (ushort)1);
        var solidChunk = new FarChunk(full, []);
        var output = new List<PackedVoxelVertex>();
        FarRegionMesher.Build((x, y, z) => x is 0 or 1 && y is 0 or 1 && z is 0 or 1 ? solidChunk : null, output);
        Check(output.Count == 6 * 4 * 4, "A solid region must be six sides of four 16x16 quads.");
        output.Clear();
        FarRegionMesher.Build((_, _, _) => solidChunk, output);
        Check(output.Count == 0, "Neighbouring regions must cull the shared faces.");

        var builder = new FarChunkBuilder();
        var slab = new bool[4096];
        Array.Fill(slab, true, 0, 2048);
        var colors = new byte[4096];
        Array.Fill(colors, (byte)1, 0, 1500);
        builder.AddShape(2, 3, 4, slab, colors, [4, 7]);
        builder.AddVoxels(5, 5, 5, 0, 0, 0, 16, 16, 8, 10);
        builder.AddVoxels(5, 5, 5, 0, 0, 8, 16, 16, 16, 10);
        builder.SetCube(9, 9, 9, 13);
        builder.AddVoxels(9, 10, 9, 0, 0, 0, 16, 2, 16, 13);
        FarChunk chunk = builder.Build();
        Check(chunk.IsCube(5, 5, 5) && chunk.IsCube(9, 9, 9), "Full voxel groups must become cubes.");
        Check(chunk.Boxes.Length == 2 && chunk.Boxes.Any(b => b is { X: 2, MaxY: 8, MaxX: 16, Material: 7 }),
            "A slab must become its bounding box with the dominant material.");

        // The box resting on a cube loses the covered bottom; the slab keeps all six.
        output.Clear();
        FarRegionMesher.Build((x, y, z) => (x, y, z) == (1, 0, 0) ? chunk : null, output);
        Check(output.Count == (6 + 6 + 6 + 5) * 4, "Far region boxes were not culled against cubes.");
        // The tops of the slab (7) and of the plate on the cube (13) lie inside their blocks.
        var inner = output.Where(v => (v.Normal & PackedVoxelVertexBuilder.InnerFace) != 0).ToArray();
        Check(inner.Length == 2 * 4 && inner.All(v => v.Normal == PackedVoxelVertexBuilder.InnerFace) &&
              inner.Count(v => v.Layer == 6) == 4 && inner.Count(v => v.Layer == 12) == 4,
            "Only faces inside a block are marked as inner.");
        float top = output.Where(v => v.Layer == 6 && (v.Normal & 7) == 0)
            .Max(v => PackedVoxelVertexBuilder.DecodePosition(v.Y));
        float right = output.Where(v => v.Layer == 8).Max(v => PackedVoxelVertexBuilder.DecodePosition(v.X));
        Check(MathF.Abs(top - 3.5f) < 0.01f && MathF.Abs(right - 19f) < 0.01f,
            "Far box vertices are not at their region-local positions.");

        var tiny = new FarChunkBuilder();
        tiny.AddBox(1, 1, 1, 0, 0, 0, 16, 8, 16, 2048, 4, micro: true);
        output.Clear();
        FarRegionMesher.Build((x, y, z) => (x, y, z) == (0, 0, 0) ? tiny.Build() : null, output);
        Check(output.Count == 6 * 4 && output.All(v => (v.Normal & PackedVoxelVertexBuilder.InnerFace) == 0),
            "Microvoxels are lit like cubes, also inside their block.");

        // 1.6 mirrored microvoxel textures on the bottom (v), west and north (u) faces.
        foreach (PackedVoxelVertex v in output)
        {
            float x = PackedVoxelVertexBuilder.DecodePosition(v.X) - 1f, y = PackedVoxelVertexBuilder.DecodePosition(v.Y) - 1f;
            float z = PackedVoxelVertexBuilder.DecodePosition(v.Z) - 1f;
            float u = v.U * 16f / ushort.MaxValue, w = v.V * 16f / ushort.MaxValue;
            (float wantU, float wantV) = v.Normal switch
            {
                0 => (x, z), 1 => (x, 1f - z), 2 => (z, y), 3 => (1f - z, y), 4 => (x, y), _ => (1f - x, y)
            };
            Check(MathF.Abs(u - wantU) < 0.01f && MathF.Abs(w - wantV) < 0.01f,
                $"Microvoxel face {v.Normal} has the wrong texture orientation.");
        }
    }

    private static void VerifyLightVolume()
    {
        const int edge = ChunkLightVolume.Edge;
        static int At(int x, int y, int z) => (x + 1 + edge * (y + 1 + edge * (z + 1))) * 2;
        var occupancy = new byte[ChunkLightVolume.CellCount];
        Check(ChunkLightVolume.Build(occupancy, default, default) is null, "Open sky needs no light volume.");

        // A floor under open sky: air stays full, the floor holds the soft-corner value.
        for (int z = -1; z <= 16; z++)
        for (int x = -1; x <= 16; x++)
            occupancy[At(x, 0, z) / 2] = 1;
        byte[] floor = ChunkLightVolume.Build(occupancy, default, default)!;
        Check(floor[At(5, 1, 5)] == 255 && floor[At(5, 0, 5)] == 140 && floor[At(5, 0, 5) + 1] == 0,
            "Solid cells must store about 0.55 of the neighbouring air.");

        var sun = new byte[ChunkLightVolume.CellCount];
        Array.Fill(sun, (byte)3);
        byte[] lit = ChunkLightVolume.Build(occupancy, sun, [new ChunkLightSource(5, 0, 5, 4)])!;
        Check(lit[At(5, 1, 5)] == 109 && lit[At(5, 1, 5) + 1] == 255,
            "Skylight levels or a light block's own face are wrong.");
        Check(lit[At(7, 1, 5) + 1] is > 0 and < 255 && lit[At(12, 1, 5) + 1] == 0 &&
            lit[At(5, 0, 5) + 1] == 140, "Block light does not fall off with distance.");
        Check(ChunkLightVolume.Build(occupancy, default, default, 1f) is null,
            "Without corner shading an unshadowed floor is the default.");

        Array.Fill(occupancy, (byte)1);
        Check(ChunkLightVolume.Build(occupancy, default, default) is null, "A buried chunk needs no light volume.");
    }
}
