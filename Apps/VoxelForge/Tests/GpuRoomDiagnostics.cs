namespace VoxelForge.Native;

/// <summary>What gives way when GPU memory is full, and when the view grows again.</summary>
[RegressionSuite]
internal static class GpuRoomDiagnostics
{
    private const long Mb = 1024 * 1024;
    private static readonly StreamingFocus Still = new(8, 8, 8, 8, 8, 8, 0, -1);

    public static void RunAll()
    {
        Order();
        ActiveDistanceProtection();
        Victims();
        Cap();
        Growth();
        Slots();
        Comparisons();
        Console.WriteLine("PASS: GPU memory drops cached chunks, then far regions, only what helps, and grows back without pumping.");
    }

    private static RoomCandidate Region(int x, int z, bool far = true, StreamingFocus? focus = null) =>
        GpuRoom.Region((x, 0, z), [(x * 2, 0, z * 2), (x * 2 + 1, 0, z * 2 + 1)], far, (0, 0, 0), focus ?? Still);

    private static void Order()
    {
        // The answer flips on every question, as when the UI thread caches and trims.
        var asked = new Dictionary<(int X, int Y, int Z), int>();
        bool Flipping((int X, int Y, int Z) chunk)
        {
            int count = asked[chunk] = asked.GetValueOrDefault(chunk) + 1;
            return (count + chunk.X + chunk.Z & 1) == 0;
        }
        var focus = Still with { IsCached = Flipping };
        var list = new List<RoomCandidate>();
        for (int x = -6; x <= 6; x++)
        for (int z = -6; z <= 6; z++)
        {
            if (focus.IsCached!((x, 1, z))) list.Add(GpuRoom.CachedChunk((x, 1, z), (0, 0, 0), Still));
            list.Add(Region(x, z, far: (x & 1) == 0, focus: focus));
        }
        Require(asked.Values.All(count => count == 1), "Regions ask nothing of the cache.");
        GpuRoom.Sort(list);
        int cached = list.Count(c => c.Cached), far = list.Count(c => !c.Cached && c.Far);
        Require(cached > 0 && list.Take(cached).All(c => c.Cached), "Cached chunks go first.");
        Require(far > 0 && list.Skip(cached).Take(far).All(c => c.Far) &&
            list.Skip(cached + far).All(c => !c.Far), "Far regions go before full ones.");
        for (int i = cached + 1; i < cached + far; i++)
            Require(list[i - 1].Radius > list[i].Radius ||
                (list[i - 1].Radius == list[i].Radius && list[i - 1].Distance >= list[i].Distance), "Outermost first.");
        var ring = new List<RoomCandidate> { Region(0, -4), Region(0, 4), Region(0, -6) };
        GpuRoom.Sort(ring);
        Require(ring[0].Key.Z == -6 && ring[1].Key.Z == 4 && ring[2].Key.Z == -4 &&
            ring[1].Radius == ring[2].Radius, "Outermost first; in one ring the one behind.");
        Require(Region(3, 0).Radius == 6, "A region's radius is that of its nearest chunk.");
    }

    private static void ActiveDistanceProtection()
    {
        Require(StreamingPolicy.IsWithinActiveRenderDistance(0, 0, 0, 8, 8, 8, 16, 4),
            "The camera chunk is protected.");
        Require(StreamingPolicy.IsWithinActiveRenderDistance(1, 2, 0, 8, 8, 8, 24, 3),
            "A chunk inside the horizontal and vertical active ranges is protected.");
        Require(StreamingPolicy.IsWithinActiveRenderDistance(2, 0, 0, 8, 8, 8, 24, 3),
            "A chunk crossing the horizontal active-range boundary is protected.");
        Require(!StreamingPolicy.IsWithinActiveRenderDistance(3, 0, 0, 8, 8, 8, 24, 3),
            "A chunk wholly beyond the horizontal active range remains eligible.");
        Require(!StreamingPolicy.IsWithinActiveRenderDistance(0, 4, 0, 8, 8, 8, 24, 3),
            "A chunk beyond the vertical active range remains eligible.");
        Require(!StreamingPolicy.IsWithinActiveRenderDistance(4, 0, 0, 8, 8, 8, 0, 3),
            "No active horizontal radius means no distance protection.");

        // A shortened adaptive draw distance must not weaken protection for the
        // configured active render distance.
        StreamingFocus adaptive = Still with
        {
            ActiveRenderBlocks = 48,
            DrawnBlocks = 16,
            ActiveVerticalChunks = 3
        };
        RoomCandidate visibleCached = GpuRoom.CachedChunk((2, 0, 0), (0, 0, 0), adaptive);
        Require(!GpuRoom.CanEvict(visibleCached, adaptive),
            "A cached chunk inside active render distance stays protected even when drawn distance is shorter.");
        RoomCandidate distantCached = GpuRoom.CachedChunk((5, 0, 0), (0, 0, 0), adaptive);
        Require(GpuRoom.CanEvict(distantCached, adaptive),
            "A cached chunk wholly outside active render distance remains eligible.");

        RoomCandidate touchingRegion = GpuRoom.Region((1, 0, 0),
            [(2, 0, 0), (3, 0, 0)], far: true, (0, 0, 0), adaptive);
        Require(!GpuRoom.CanEvict(touchingRegion, adaptive),
            "A whole region is protected when any of its eight chunks overlaps the active view.");
        RoomCandidate distantRegion = GpuRoom.Region((2, 0, 0),
            [(4, 0, 0), (5, 0, 0)], far: true, (0, 0, 0), adaptive);
        Require(GpuRoom.CanEvict(distantRegion, adaptive),
            "A whole region outside the active view remains eligible.");

        StreamingFocus moved = adaptive with { X = 120, Z = 8 };
        Require(GpuRoom.CanEvict(visibleCached, moved) && !GpuRoom.CanEvict(visibleCached, adaptive),
            "Eviction eligibility follows the latest camera focus.");
        Require(!GpuRoom.CanEvict(distantCached, null),
            "Missing camera focus fails closed instead of evicting unknown visibility.");
    }

    private static void Victims()
    {
        var sorted = new List<RoomCandidate> { Region(0, -8), Region(0, -7), Region(0, -5), Region(0, -2, far: false) };
        GpuRoom.Sort(sorted);
        RoomCandidate incoming = Region(0, -4);

        // A region whose chunks have nothing of their own on the card is not a victim.
        int cursor = 0;
        Require(GpuRoom.TryNext(sorted, ref cursor, incoming, c => c.Key.Z != -8, out RoomCandidate victim) &&
            victim.Key.Z == -7, "What frees nothing is passed over.");
        Require(GpuRoom.TryNext(sorted, ref cursor, incoming, _ => true, out victim) && victim.Key.Z == -5,
            "One region at a time, whatever its size.");
        Require(!GpuRoom.TryNext(sorted, ref cursor, incoming, _ => true, out _), "Nothing farther is left.");
        cursor = 0;
        Require(!GpuRoom.TryNext(sorted, ref cursor, incoming, _ => false, out _), "Nothing frees anything.");
        cursor = 0;
        Require(!GpuRoom.TryNext(sorted, ref cursor, Region(0, -8), _ => true, out _),
            "The farthest gets no room, and is not its own victim.");

        // Behind and weighted farther, but no farther out than the incoming one.
        cursor = 0;
        Require(!GpuRoom.TryNext(new List<RoomCandidate> { Region(0, 3) }, ref cursor, Region(0, -5),
            _ => true, out _), "A victim nearer than the incoming one would take it out of view too.");

        RoomCandidate old = GpuRoom.CachedChunk((0, 0, 1), (0, 0, 0), Still);
        cursor = 0;
        Require(GpuRoom.TryNext(new List<RoomCandidate> { old }, ref cursor, incoming, _ => true, out _),
            "A cached chunk gives way however near it is.");
        cursor = 0;
        Require(!GpuRoom.TryNext(sorted, ref cursor, old, _ => true, out _), "A cached chunk drops nothing in view.");
    }

    private static void Cap()
    {
        Require(GpuRoom.CapAfter(Region(0, -8)) == Region(0, -8).Radius - 1, "Just inside what went.");
        Require(GpuRoom.CapAfter(Region(0, 0)) == StreamingPolicy.MinimumRadius, "At least three chunks.");
    }

    private static void Growth()
    {
        const long limit = 448 * Mb;
        // 40 MB of the budget left and 30 MB free inside the vertex buffer.
        long free = GpuRoom.FreeBytes(limit, limit - 40 * Mb, 288 * Mb, 258 * Mb);
        Require(free == 70 * Mb, "Free ranges count.");
        // 2000 chunks hold 200 MB with their far meshes: 100 KB each, however little a chunk holds itself.
        Require(GpuRoom.RingBytes(200, 200 * Mb, 2000, 7) == 200 * (200 * Mb / 2000), "Far meshes are in the estimate.");
        Require(GpuRoom.RingBytes(3, 0, 0, 7) == 21, "Nothing loaded: the fallback.");

        var distance = new StreamingDistance();
        distance.Lowered(0, 8);
        Require(!GpuRoom.StepGrowth(distance, 10, 16, limit, free, _ => 30 * Mb), "A ring needs a tenth to spare.");
        Require(GpuRoom.StepGrowth(distance, 10, 16, limit, free, _ => 20 * Mb) && distance.Cap == 9, "Grows.");

        // The ring did not hold: the next try waits longer, and a full card gets none.
        distance.Lowered(11, 8);
        Require(!GpuRoom.StepGrowth(distance, 12.5, 16, limit, free, _ => 20 * Mb), "Waits longer after a failed try.");
        Require(GpuRoom.StepGrowth(distance, 13.5, 16, limit, free, _ => 20 * Mb), "Tries again.");
        distance.Lowered(14, 8);
        int raises = 0;
        for (double seconds = 14; seconds < 34; seconds += 0.25)
            if (GpuRoom.StepGrowth(distance, seconds, 16, limit, 10 * Mb, _ => 20 * Mb)) raises++;
        Require(raises == 0 && distance.Cap == 8, "Standing still with a full card changes nothing.");
    }

    private static void Slots()
    {
        const long limit = 448 * Mb, layer = 2 * Mb;
        static GpuSlots Light(int used, int free, int spare = 100) =>
            new(new SlotUse(used, free, 196, layer, spare), default, default, default, 1000);
        static bool Fit(in GpuSlots slots, long left, bool failed = false, GpuShortage shortage = GpuShortage.Light) =>
            GpuRoom.SlotsFit(200, 200, 1000, slots, left, shortage, failed);

        // Much free in the vertex buffer, no light slot left: no growth, however long it waits.
        long free = GpuRoom.FreeBytes(limit, limit - Mb, 305 * Mb, 4 * Mb);
        var distance = new StreamingDistance();
        distance.Lowered(0, 14);
        int raises = 0;
        for (double seconds = 0; seconds < 40; seconds += 0.25)
            if (GpuRoom.StepGrowth(distance, seconds, 16, limit, free, _ => Mb,
                    _ => Fit(Light(800, 0), Mb))) raises++;
        Require(raises == 0 && distance.Cap == 14, "No light slot, no ring.");

        // 200 chunks of which 80 % hold a slot: 176 with a tenth to spare.
        Require(Fit(Light(800, 176), 0) && !Fit(Light(800, 175), 0), "Free slots, scaled by the share.");
        Require(Fit(Light(800, 0), layer) && !Fit(Light(800, 0), layer - 1), "What the budget can still add.");
        Require(!Fit(Light(800, 0, spare: 0), limit), "A pool at its largest cannot grow.");
        Require(Fit(Light(0, 0), 0), "A world without light needs no slot.");
        Require(!Fit(Light(800, 219), 0, failed: true) && Fit(Light(800, 220), 0, failed: true),
            "After a failed try, room for a slot in every chunk.");
        Require(Fit(Light(800, 176), 0, failed: true, GpuShortage.Vertices), "Only of what ran out.");
        var full = new SlotUse(800, 0, 128, layer, 0);
        Require(!Fit(new GpuSlots(default, full, default, default, 1000), 0) &&
            !Fit(new GpuSlots(default, default, full, default, 1000), 0) &&
            !Fit(new GpuSlots(default, default, default, full, 1000), 0), "Ray pools count too.");

        // A full cell pool: a far-only ring takes no ray slot, the full chunks of a ring do.
        var cells = new SlotUse(118, 10, 128, layer, 0);
        var ray = new GpuSlots(default, cells, cells, cells, 200);
        Require(GpuRoom.SlotsFit(500, 0, 1000, ray, 0, GpuShortage.Ray, failed: true), "Far-only: nothing needed.");
        Require(GpuRoom.SlotsFit(500, 15, 1000, ray, 0, GpuShortage.Ray, false) &&
            !GpuRoom.SlotsFit(500, 16, 1000, ray, 0, GpuShortage.Ray, false), "Share of the full chunks.");
        Require(!GpuRoom.SlotsFit(500, 10, 1000, ray, 0, GpuShortage.Ray, failed: true),
            "After a failed try, a slot for every full chunk.");
        Require(!GpuRoom.SlotsFit(500, 0, 1000, Light(800, 0) with { FullChunks = 200 }, 0, GpuShortage.Ray, false),
            "Far-only chunks still take light.");

        Require(!distance.LastRaiseFailed, "Nothing raised, nothing failed.");
        Require(GpuRoom.StepGrowth(distance, 100, 16, limit, free, _ => Mb, _ => true), "Grows with slots.");
        distance.Lowered(101, 14);
        Require(distance.LastRaiseFailed, "Taken back at once.");

        // At the requested distance the lift adds the ring kept beyond the view: no slot, no lift.
        var reached = new StreamingDistance();
        reached.Lowered(0, 16);
        for (double seconds = 0; seconds < 40; seconds += 0.25)
            Require(!GpuRoom.StepGrowth(reached, seconds, 16, limit, free, _ => Mb, _ => Fit(Light(800, 0), Mb)),
                "No light slot, no lift.");
        Require(GpuRoom.StepGrowth(reached, 40, 16, limit, free, _ => Mb, _ => true) &&
            reached.Cap == int.MaxValue, "Lifted once it fits.");

        // One below the requested distance: first up to it, then, after the wait, no cap.
        reached.Lowered(100, 15);
        Require(GpuRoom.StepGrowth(reached, 110, 16, limit, free, _ => Mb) && reached.Cap == 16, "Not past the check.");
        Require(!GpuRoom.StepGrowth(reached, 110.5, 16, limit, free, _ => Mb), "The lift waits too.");
    }

    private static void Comparisons()
    {
        static FarChunk Chunk(ushort last) => new(null,
            [new FarBox(0, 0, 0, 0, 0, 0, 16, 16, 16, 1, Colors: [1, 2, last])]);
        Require(Chunk(3).Same(Chunk(3)), "Equal colours in new arrays are the same.");
        Require(!Chunk(3).Same(Chunk(4)), "Another colour is not.");

        var ranges = new GpuRangeAllocator(1024);
        ranges.TryAllocate(256, out int a);
        ranges.TryAllocate(128, out _);
        ranges.TryResizeInPlace(a, 256, 64);
        Require(ranges.Used == 192, "Used bytes after shrinking.");
        ranges.TryResizeInPlace(a, 64, 256);
        ranges.Free(a, 256);
        Require(ranges.Used == 128, "Used bytes after freeing.");
        ranges.Reset();
        Require(ranges.Used == 0, "Used bytes after a reset.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
