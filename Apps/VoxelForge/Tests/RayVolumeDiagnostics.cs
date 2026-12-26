using System.Numerics;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class RayVolumeDiagnostics
{
    public static void RunAll()
    {
        VerifyShapePacking();
        VerifyLayersAndKeys();
        VerifyChunkVolume();
        VerifyTraversalAgainstBruteForce();
        VerifyStopMarker();
        VerifyBoxJumps();
        VerifySealedRooms();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool[] RandomShape(Random random)
    {
        var shape = new bool[4096];
        switch (random.Next(6))
        {
            case 0: // sparse dust
                for (int i = 0; i < 40; i++) shape[random.Next(4096)] = true;
                break;
            case 1: // dense noise
                for (int i = 0; i < 4096; i++) shape[i] = random.Next(3) == 0;
                break;
            case 2: // one voxel
                shape[random.Next(4096)] = true;
                break;
            case 3: // one solid box: full cube, slab, pillar or plate
                int kind = random.Next(4);
                Fill(shape,
                    kind == 0 ? (0, 0, 0, 15, 15, 15) :
                    kind == 1 ? (0, 0, 0, 15, random.Next(1, 16), 15) :
                    kind == 2 ? (5, 0, 5, 10, 15, 10) :
                    (random.Next(8), random.Next(8), random.Next(8), random.Next(8, 16), random.Next(8, 16), random.Next(8, 16)));
                break;
            default: // boxes
                for (int box = 0; box < 3; box++)
                {
                    int x0 = random.Next(16), y0 = random.Next(16), z0 = random.Next(16);
                    int x1 = random.Next(x0, 16), y1 = random.Next(y0, 16), z1 = random.Next(z0, 16);
                    Fill(shape, (x0, y0, z0, x1, y1, z1));
                }
                break;
        }
        return shape;
    }

    private static void Fill(bool[] shape, (int X0, int Y0, int Z0, int X1, int Y1, int Z1) box)
    {
        for (int y = box.Y0; y <= box.Y1; y++)
            for (int z = box.Z0; z <= box.Z1; z++)
                for (int x = box.X0; x <= box.X1; x++) shape[x + 16 * (z + 16 * y)] = true;
    }

    private static void VerifyShapePacking()
    {
        var random = new Random(1);
        for (int iteration = 0; iteration < 200; iteration++)
        {
            bool[] source = RandomShape(random);
            RayShapeData shape = RayShapeData.FromOccupancy(source)!;
            ulong coarse = 0;
            int count = 0, minX = 16, minY = 16, minZ = 16, maxX = 0, maxY = 0, maxZ = 0;
            for (int y = 0; y < 16; y++)
                for (int z = 0; z < 16; z++)
                    for (int x = 0; x < 16; x++)
                    {
                        bool set = source[x + 16 * (z + 16 * y)];
                        // The documented Demo 7 packing, spelled out independently.
                        int texel = x / 4 + 4 * (y / 4 + 4 * (z / 8));
                        bool packedSet = (shape.Bits[texel * 4 + x % 4] >> (y % 4 + z % 8 * 4) & 1u) != 0;
                        Check(set == packedSet && set == shape.IsOccupied(x, y, z), "Shape bit packing mismatch.");
                        if (!set) continue;
                        count++;
                        coarse |= 1UL << (x / 4 + 4 * (y / 4 + 4 * (z / 4)));
                        minX = Math.Min(minX, x); minY = Math.Min(minY, y); minZ = Math.Min(minZ, z);
                        maxX = Math.Max(maxX, x + 1); maxY = Math.Max(maxY, y + 1); maxZ = Math.Max(maxZ, z + 1);
                    }
            Check(shape.OccupiedCount == count && shape.CoarseMask == coarse, "Shape count or coarse mask mismatch.");
            Check((shape.MinX, shape.MinY, shape.MinZ, shape.MaxX, shape.MaxY, shape.MaxZ) ==
                (minX, minY, minZ, maxX, maxY, maxZ), "Shape bounds mismatch.");
            uint b = shape.PackedBounds;
            Check((b & 31) == minX && (b >> 25 & 31) == maxZ, "Packed bounds mismatch.");
            bool solid = count == (maxX - minX) * (maxY - minY) * (maxZ - minZ);
            Check(shape.IsSolidBox == solid && ((b & RayShapeData.SolidBoxBit) != 0) == solid, "Solid box flag mismatch.");
            int volume = (maxX - minX) * (maxY - minY) * (maxZ - minZ);
            bool test = volume <= 2048 || (solid && volume < 4096);
            Check(shape.WorthBoundsTest == test && ((b & RayShapeData.TestBoundsBit) != 0) == test,
                "Bounds test flag mismatch.");
        }
        Check(RayShapeData.FromOccupancy(new bool[4096]) is null, "Empty shape must be null.");
    }

    private static void VerifyLayersAndKeys()
    {
        var layers = new ushort[4096];
        layers[1 + 16 * (2 + 16 * 3)] = 3001; // x=1 z=2 y=3
        layers[5] = 3001;
        RayShapeData uniform = RayShapeData.FromLayers(layers, out ushort layerBase)!;
        Check(!uniform.HasMaterials && layerBase == 3000 && uniform.IsOccupied(1, 3, 2), "Uniform layers mismatch.");
        layers[5] = 7;
        RayShapeData mixed = RayShapeData.FromLayers(layers, out layerBase)!;
        Check(mixed.HasMaterials && layerBase == 0, "Mixed layers must keep materials.");
        Check(mixed.Materials[1 + 16 * (3 + 16 * 2)] == 3001 && mixed.Materials[5] == 7, "Material layout mismatch.");
        var occupancy = new bool[4096];
        for (int i = 0; i < 4096; i++) occupancy[i] = layers[i] != 0;
        Check(RayShapeData.FromOccupancy(occupancy)!.ContentKey == uniform.ContentKey, "Equal content must share a key.");
        Check(mixed.ContentKey != uniform.ContentKey, "Materials must change the content key.");
        layers[5] = 8;
        Check(RayShapeData.FromLayers(layers, out _)!.ContentKey != mixed.ContentKey, "Material values must change the key.");
    }

    private static void VerifyChunkVolume()
    {
        var a = new bool[4096];
        a[2 + 16 * (4 + 16 * 3)] = true; // x=2 y=3 z=4
        var b = new bool[4096];
        b[0] = true;
        var builder = new RayChunkVolume.Builder();
        builder.SetStop(15, 15, 15);
        Check(builder.Build() is null, "Stops alone must not create a volume.");
        builder.SetShape(1, 2, 3, RayShapeData.FromOccupancy(b)!, 9);
        builder.SetShape(1, 2, 3, RayShapeData.FromOccupancy(a)!, 12); // overwrite drops the first shape
        builder.SetShape(5, 2, 3, RayShapeData.FromOccupancy(a)!, 15);
        RayChunkVolume volume = builder.Build()!;
        Check(volume.Shapes.Length == 1, "Shapes must be deduplicated and unused ones dropped.");
        Check(volume.Cells[1 + 16 * (2 + 16 * 3)] == (1u | 12u << 16) &&
            volume.Cells[5 + 16 * (2 + 16 * 3)] == (1u | 15u << 16) &&
            volume.Cells[4095] == RayChunkVolume.StopMarker, "Cell encoding mismatch.");
        Check((volume.MinX, volume.MinY, volume.MinZ, volume.MaxX, volume.MaxY, volume.MaxZ) ==
            (18, 35, 52, 83, 36, 53), "Chunk bounds mismatch.");
        Check(volume.CoarseMask == (1UL << 0 | 1UL << 1 | 1UL << 63), "Chunk coarse mask mismatch.");
    }

    // Entry and exit of a ray through a box; false when missed or behind the origin.
    private static bool Slab(Vector3 o, Vector3 d, Vector3 low, Vector3 high, out double entry, out double exit)
    {
        entry = 0;
        exit = double.MaxValue;
        for (int a = 0; a < 3; a++)
        {
            double origin = a == 0 ? o.X : a == 1 ? o.Y : o.Z, dir = a == 0 ? d.X : a == 1 ? d.Y : d.Z;
            double lo = a == 0 ? low.X : a == 1 ? low.Y : low.Z, hi = a == 0 ? high.X : a == 1 ? high.Y : high.Z;
            if (dir == 0)
            {
                if (origin < lo || origin > hi) return false;
                continue;
            }
            double t0 = (lo - origin) / dir, t1 = (hi - origin) / dir;
            entry = Math.Max(entry, Math.Min(t0, t1));
            exit = Math.Min(exit, Math.Max(t0, t1));
        }
        return entry <= exit;
    }

    private static void VerifyTraversalAgainstBruteForce()
    {
        var random = new Random(2);
        int hits = 0, misses = 0, maxSteps = 0, multiBoxWorlds = 0;
        for (int world = 0; world < 24; world++)
        {
            var builder = new RayChunkVolume.Builder();
            var placed = new Dictionary<(int X, int Y, int Z), (RayShapeData Shape, ushort Layer)>();
            int cellCount = world % 3 == 0 ? 3 : world % 3 == 1 ? 40 : 400;
            var library = new List<(RayShapeData, ushort)>();
            for (int i = 0; i < 6; i++)
            {
                bool[] source = RandomShape(random);
                if (i % 2 == 0)
                    library.Add((RayShapeData.FromOccupancy(source)!, (ushort)(i * 3)));
                else
                {
                    var layers = new ushort[4096];
                    for (int v = 0; v < 4096; v++)
                        if (source[v]) layers[v] = (ushort)(1 + 3 * random.Next(500));
                    RayShapeData shape = RayShapeData.FromLayers(layers, out ushort layer)!;
                    library.Add((shape, layer));
                }
            }
            // Some worlds are clustered, so that the volume has several proxy boxes.
            var cluster = (random.Next(12), random.Next(12), random.Next(12));
            for (int i = 0; i < cellCount; i++)
            {
                var cell = (random.Next(16), random.Next(16), random.Next(16));
                if (world % 4 == 3)
                    cell = i % 2 == 0 ? (cluster.Item1 + random.Next(4), cluster.Item2 + random.Next(4), cluster.Item3 + random.Next(4))
                        : (random.Next(3), 15 - random.Next(3), random.Next(16));
                var (shape, layer) = library[random.Next(library.Count)];
                builder.SetShape(cell.Item1, cell.Item2, cell.Item3, shape, layer);
                placed[cell] = (shape, layer);
            }
            RayChunkVolume volume = builder.Build()!;
            multiBoxWorlds += volume.Boxes.Length > 1 ? 1 : 0;
            var voxels = new List<Vector3>();
            foreach (var (cell, value) in placed)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        for (int x = 0; x < 16; x++)
                            if (value.Shape.IsOccupied(x, y, z))
                                voxels.Add(new Vector3(cell.X * 16 + x, cell.Y * 16 + y, cell.Z * 16 + z));
            // The proxy boxes cover every voxel exactly once.
            for (int i = 0; i < volume.Boxes.Length; i++)
                for (int j = i + 1; j < volume.Boxes.Length; j++)
                    Check(!volume.Boxes[i].Box.Overlaps(volume.Boxes[j].Box), "Proxy boxes must not overlap.");
            foreach (Vector3 v in voxels)
                Check(Array.Exists(volume.Boxes, p => !p.IsSealed && v.X >= p.Box.MinX && v.X < p.Box.MaxX &&
                    v.Y >= p.Box.MinY && v.Y < p.Box.MaxY && v.Z >= p.Box.MinZ && v.Z < p.Box.MaxZ),
                    "A voxel is outside every proxy box.");

            for (int ray = 0; ray < 250; ray++)
            {
                Vector3 Point(float spread) => new(
                    (float)random.NextDouble() * spread - (spread - 256) / 2,
                    (float)random.NextDouble() * spread - (spread - 256) / 2,
                    (float)random.NextDouble() * spread - (spread - 256) / 2);
                Vector3 origin = Point(ray % 2 == 0 ? 256 : 1600);
                // Mostly aim at real voxels so that hits are common.
                Vector3 target = ray % 4 == 0 ? Point(256) : voxels[random.Next(voxels.Count)] +
                    new Vector3((float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble());
                if (ray % 10 == 1) origin = new Vector3(target.X, target.Y, origin.Z); // axis aligned
                if (ray % 10 == 3) origin = new Vector3(origin.X, target.Y, target.Z);
                if (ray % 10 == 5) origin = new Vector3(target.X, origin.Y, target.Z);
                if (ray % 10 == 7)
                {
                    // Exact diagonals from integer points: every crossing is an edge or corner tie.
                    target = new Vector3(MathF.Floor(target.X), MathF.Floor(target.Y), MathF.Floor(target.Z));
                    origin = target - 300 * new Vector3(random.Next(2) * 2 - 1, random.Next(2) * 2 - 1,
                        ray % 20 == 7 ? 0 : random.Next(2) * 2 - 1);
                }
                Vector3 direction = Vector3.Normalize(target - origin);

                // Exhaustive reference: intersect every voxel, slightly grown and shrunk so
                // that exact edge grazes are allowed to go either way.
                const float Margin = 0.002f;
                double earliest = double.MaxValue, latest = double.MaxValue;
                foreach (Vector3 voxel in voxels)
                {
                    if (!Slab(origin, direction, voxel - new Vector3(Margin), voxel + new Vector3(1 + Margin),
                        out double entry, out _)) continue;
                    earliest = Math.Min(earliest, entry);
                    if (Slab(origin, direction, voxel + new Vector3(Margin), voxel + new Vector3(1 - Margin),
                        out double inner, out _))
                        latest = Math.Min(latest, inner);
                }

                for (int draw = 0; draw < 2; draw++)
                {
                RayVolumeHit hit;
                bool found = draw == 0 ? RayVolumeTraversal.Trace(volume, origin, direction, out hit)
                    : TraceBoxes(volume, origin, direction, out hit);
                string where = $"world {world} ray {ray} draw {draw} origin {origin} direction {direction}";
                if (!found)
                {
                    Check(latest == double.MaxValue, $"DDA missed a voxel at t={latest}: {where}");
                    misses++;
                    continue;
                }
                hits++;
                maxSteps = Math.Max(maxSteps, hit.Steps);
                Check(hit.T >= earliest - 0.01 && hit.T <= latest + 0.01,
                    $"DDA t={hit.T} outside [{earliest}, {latest}]: {where}");
                var key = (hit.X >> 4, hit.Y >> 4, hit.Z >> 4);
                Check(placed.TryGetValue(key, out var owner) &&
                    owner.Shape.IsOccupied(hit.X & 15, hit.Y & 15, hit.Z & 15), $"DDA hit an empty voxel: {where}");
                int expectedLayer = owner.Shape.HasMaterials
                    ? owner.Shape.Materials[(hit.X & 15) + 16 * ((hit.Y & 15) + 16 * (hit.Z & 15))] - 1
                    : owner.Layer;
                Check(hit.LayerBase == expectedLayer, $"DDA material mismatch: {where}");

                // The hit point lies on the reported face of the reported voxel.
                Vector3 point = origin + direction * hit.T;
                Vector3 low = new(hit.X, hit.Y, hit.Z);
                Vector3 clamped = Vector3.Clamp(point, low, low + Vector3.One);
                Check(Vector3.Distance(point, clamped) < 0.01f, $"Hit point is off its voxel: {where}");
                if (hit.Axis < 0)
                    Check(hit.T == 0, $"Only a start inside a voxel has no face: {where}");
                else
                {
                    float p = hit.Axis == 0 ? point.X : hit.Axis == 1 ? point.Y : point.Z;
                    float d = hit.Axis == 0 ? direction.X : hit.Axis == 1 ? direction.Y : direction.Z;
                    int v = hit.Axis == 0 ? hit.X : hit.Axis == 1 ? hit.Y : hit.Z;
                    Check(MathF.Abs(p - (v + (hit.Sign > 0 ? 1 : 0))) < 0.01f && d * hit.Sign < 0,
                        $"Wrong hit face: {where}");
                }
                }
            }
        }
        Check(multiBoxWorlds > 3, "The proxy boxes are not exercised.");
        Check(hits > 3000 && misses > 300, $"Ray mix is not exercising both outcomes ({hits}/{misses}).");
        Check(maxSteps < 200, $"Empty-space skipping is not effective ({maxSteps} steps).");
    }

    // The draw: one fragment per proxy box, the depth test keeps the nearest hit.
    private static bool TraceBoxes(RayChunkVolume volume, Vector3 origin, Vector3 direction, out RayVolumeHit nearest)
    {
        nearest = default;
        bool found = false;
        foreach (RayChunkVolume.Proxy proxy in volume.Boxes)
            if (RayVolumeTraversal.Trace(volume, proxy.Box, origin, direction, out RayVolumeHit hit) &&
                (!found || hit.T < nearest.T))
                (nearest, found) = (hit, true);
        return found;
    }

    private static void VerifySealedRooms()
    {
        var full = new bool[4096];
        Array.Fill(full, true);
        var post = new bool[4096];
        Fill(post, (6, 0, 6, 9, 15, 9));
        RayShapeData shape = RayShapeData.FromOccupancy(post)!, cube = RayShapeData.FromOccupancy(full)!;

        // Walls at 4 and 9 around a 4^3 room with two posts, one post outside.
        static bool Wall(int x, int y, int z) =>
            x is >= 4 and <= 9 && y is >= 4 and <= 9 && z is >= 4 and <= 9 &&
            (x is 4 or 9 || y is 4 or 9 || z is 4 or 9);
        var builder = new RayChunkVolume.Builder();
        builder.SetShape(5, 5, 5, shape, 1);
        builder.SetShape(8, 8, 8, shape, 1);
        builder.SetShape(13, 1, 1, shape, 1);
        RayChunkVolume volume = builder.Build(Wall)!;
        var open = Array.FindAll(volume.Boxes, p => !p.IsSealed);
        var sealedBoxes = Array.FindAll(volume.Boxes, p => p.IsSealed);
        Check(open.Length == 1 && open[0].Box.MinX == 13 * 16 + 6 && sealedBoxes.Length == 2,
            "Only the content of the closed room may be sealed.");
        foreach (RayChunkVolume.Proxy proxy in sealedBoxes)
            Check(proxy.Room == new RayChunkVolume.Bounds(4 * 16, 4 * 16, 4 * 16, 10 * 16, 10 * 16, 10 * 16),
                "The room box must cover the cavity and its walls.");

        // One block missing in the wall: everything is visible from outside.
        Check(Array.TrueForAll(builder.Build((x, y, z) => Wall(x, y, z) && !(x == 4 && y == 6 && z == 6))!.Boxes,
            p => !p.IsSealed), "An opening unseals the room.");
        Check(Array.TrueForAll(builder.Build()!.Boxes, p => !p.IsSealed), "Without face culling nothing is sealed.");

        // Rock around the chunk seals a cavity at its edge, open air there does not.
        var edge = new RayChunkVolume.Builder();
        edge.SetShape(0, 0, 0, shape, 1);
        Check(edge.Build((x, y, z) => (x, y, z) != (0, 0, 0))!.Boxes[0].IsSealed, "A pocket in rock is sealed.");
        Check(!edge.Build((x, y, z) => (x, y, z) != (0, 0, 0) && x >= 0)!.Boxes[0].IsSealed,
            "Open air beside the chunk must keep the box.");

        // A full cube shape with nothing but opaque cubes around is never seen; with air it is.
        var buried = new RayChunkVolume.Builder();
        buried.SetShape(7, 7, 7, cube, 1);
        Check(buried.Build((_, _, _) => true) is null, "A buried cube shape needs no box.");
        Check(!buried.Build((x, y, z) => y <= 7)!.Boxes[0].IsSealed, "A cube shape with air above is visible.");
    }

    private static void VerifyBoxJumps()
    {
        // A slab is hit where the ray enters its box, with the right face and few steps.
        var slab = new bool[4096];
        Fill(slab, (0, 0, 0, 15, 7, 15));
        var builder = new RayChunkVolume.Builder();
        builder.SetShape(2, 1, 2, RayShapeData.FromOccupancy(slab)!, 5);
        RayChunkVolume volume = builder.Build()!;
        Check(RayVolumeTraversal.Trace(volume, new Vector3(40.5f, 200, 40.5f), -Vector3.UnitY, out var hit) &&
            hit.Y == 23 && hit.Axis == 1 && hit.Sign == 1 && MathF.Abs(hit.T - 176) < 0.01f && hit.LayerBase == 5 &&
            hit.Steps <= 1, "A solid box must be hit at once.");
        Check(RayVolumeTraversal.Trace(volume, new Vector3(0.5f, 20.5f, 40.5f), Vector3.UnitX, out hit) &&
            hit.X == 32 && hit.Axis == 0 && hit.Sign == -1 && hit.Steps <= 2, "A slab's side face mismatch.");
        // Above the slab, inside its cell: the ray misses the bounds and leaves the cell.
        Check(!RayVolumeTraversal.Trace(volume, new Vector3(0.5f, 27.5f, 40.5f), Vector3.UnitX, out _),
            "A ray past the bounds must miss.");

        // A full cube is hit where the ray enters the cell, without a test.
        var cube = new bool[4096];
        Array.Fill(cube, true);
        var whole = new RayChunkVolume.Builder();
        whole.SetShape(1, 0, 0, RayShapeData.FromOccupancy(cube)!, 0);
        whole.SetShape(9, 0, 0, RayShapeData.FromOccupancy(slab)!, 0);
        Check(RayVolumeTraversal.Trace(whole.Build()!, new Vector3(200, 12.5f, 8.5f), -Vector3.UnitX, out hit) &&
            hit.X == 31 && hit.Axis == 0 && hit.Sign == 1 && MathF.Abs(hit.T - 168) < 0.01f, "Full cube entry mismatch.");

        // A hollow cage is not solid: the ray jumps to its bounds and walks inside them.
        var cage = new bool[4096];
        Fill(cage, (4, 4, 4, 11, 4, 11));
        Fill(cage, (4, 11, 4, 11, 11, 11));
        var hollow = new RayChunkVolume.Builder();
        hollow.SetShape(0, 0, 0, RayShapeData.FromOccupancy(cage)!, 0);
        Check(RayVolumeTraversal.Trace(hollow.Build()!, new Vector3(8.5f, 8.5f, 8.5f), Vector3.UnitY, out hit) &&
            hit.Y == 11 && hit.Axis == 1 && hit.Sign == -1, "A ray inside the bounds must walk to the voxel.");
    }

    private static void VerifyStopMarker()
    {
        var full = new bool[4096];
        Array.Fill(full, true);
        var builder = new RayChunkVolume.Builder();
        builder.SetShape(0, 0, 0, RayShapeData.FromOccupancy(full)!, 0);
        builder.SetShape(8, 0, 0, RayShapeData.FromOccupancy(full)!, 0);
        var origin = new Vector3(255, 8, 8);
        Check(RayVolumeTraversal.Trace(builder.Build()!, origin, -Vector3.UnitX, out var hit) &&
            hit.X == 143 && hit.Axis == 0 && hit.Sign == 1, "Expected the nearer shape.");
        builder.SetStop(10, 0, 0);
        builder.SetShape(12, 0, 0, RayShapeData.FromOccupancy(full)!, 0);
        Check(RayVolumeTraversal.Trace(builder.Build()!, new Vector3(400, 8, 8), -Vector3.UnitX, out hit) &&
            hit.X == 207, "A shape before the stop must still hit.");
        Check(!RayVolumeTraversal.Trace(builder.Build()!, new Vector3(191, 8, 8), -Vector3.UnitX, out _),
            "The stop marker must end the ray.");
    }
}
