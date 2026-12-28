namespace VoxelForge.Native;

[RegressionSuite]
internal static class StreamingPolicyDiagnostics
{
    public static void RunAll()
    {
        VerifyNearAndOrder();
        VerifyPrediction();
        VerifyAdmission();
        VerifyDistance();
        VerifyWorkers();
        VerifyFarOnly();
        VerifyHiddenByCut();
        VerifyGpuGrowsBack();
        Console.WriteLine("Streaming policy diagnostics passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Looking along +X from the middle of chunk 0.
    private static StreamingFocus East(double aheadX = 8) => new(8, 8, 8, aheadX, 8, 8, 1, 0);

    private static void VerifyNearAndOrder()
    {
        Require(StreamingPolicy.IsNear(3, 0, 0) && StreamingPolicy.IsNear(2, -3, 2) &&
            !StreamingPolicy.IsNear(3, 0, 1) && !StreamingPolicy.IsNear(0, 4, 0), "Near is three chunks around.");
        Require(StreamingPolicy.IsBeside(1, -1, 1) && !StreamingPolicy.IsBeside(2, 0, 0) &&
            !StreamingPolicy.IsBeside(0, -2, 0) && !StreamingPolicy.IsBeside(0, 0, 2), "Beside is the touching chunks.");
        StreamingFocus east = East();
        double Rank(int x, int z) => StreamingPolicy.Priority(x, 0, z, east);
        Require(Rank(-3, 0) < Rank(4, 0), "The nearest ring comes first, also behind.");
        Require(Rank(12, 0) < Rank(-4, 0), "In front before behind, even when much farther.");
        Require(Rank(5, 0) < Rank(9, 0) && Rank(-5, 0) < Rank(-9, 0), "Distance orders inside a group.");
        Require(StreamingPolicy.Tier(6, 0, 0, east) == 1 && StreamingPolicy.Tier(-6, 0, 0, east) == 2 &&
            StreamingPolicy.Tier(0, 0, 9, east) == 2, "Front is a cone around the view.");
        Require(StreamingPolicy.Tier(-6, 0, 0, east with { ForwardX = 0 }) == 1, "No direction prefers no side.");
        Require(StreamingPolicy.Priority(12, 0, 0, East(8 + 96)) < Rank(8, 0), "The predicted position counts.");
    }

    // A slow machine draws 64 blocks: what lies beyond loads after everything else.
    private static void VerifyHiddenByCut()
    {
        StreamingFocus all = East(), cut = all with { DrawnBlocks = 64 };
        Require(!StreamingPolicy.IsHidden(30, 0, all), "Without a cut nothing is hidden.");
        Require(StreamingPolicy.IsHidden(6, 0, cut) && StreamingPolicy.IsHidden(0, -6, cut) &&
            !StreamingPolicy.IsHidden(4, 0, cut) && !StreamingPolicy.IsHidden(3, 3, cut), "One chunk past the drawn distance.");
        double Rank(int x, StreamingFocus focus) => StreamingPolicy.Priority(x, 0, 0, focus);
        Require(Rank(6, all) < Rank(-4, all), "Uncut: in front first.");
        Require(Rank(-4, cut) < Rank(6, cut), "Cut: the drawn chunk behind comes before the hidden one in front.");
        Require(Rank(6, cut) < Rank(-6, cut), "Hidden ones keep their order.");
        Require(Rank(3, cut) == Rank(3, all), "Near chunks are never put back.");
    }

    // The graphics memory was full: the distance comes back ring by ring when it fits.
    private static void VerifyGpuGrowsBack()
    {
        var distance = new StreamingDistance();
        static long Ring(int radius) => 10;
        distance.Lowered(0, 6);
        Require(distance.Cap == 6, "Taken over from the renderer.");
        Require(!distance.Step(0.5, 12, false, 50, 100, Ring), "Not at once.");
        Require(!distance.Step(2, 12, false, 85, 100, Ring), "Not without room.");
        Require(distance.Step(2, 12, false, 50, 100, Ring) && distance.Cap == 7, "Room: one ring back.");
        // It did not fit after all: the next try waits twice as long, however many notices come.
        distance.Lowered(2.5, 6);
        distance.Lowered(2.6, 6);
        Require(!distance.Step(4, 12, false, 50, 100, Ring), "A failed try waits longer.");
        Require(distance.Step(4.7, 12, false, 50, 100, Ring) && distance.Cap == 7, "Two seconds, not four.");
    }

    private static void VerifyPrediction()
    {
        var motion = new MotionPredictor();
        Require(motion.Predict(0, 1, 2, 3) == (1, 2, 3), "No samples: no lead.");
        for (int i = 0; i <= 30; i++) motion.Sample(i * 0.05, i * 0.05 * 20, 0, 0);
        var ahead = motion.Predict(1.5, 30, 0, 0);
        Require(Math.Abs(ahead.X - 50) < 1 && ahead.Y == 0, $"One second ahead at 20 blocks a second: {ahead.X}");
        Require(motion.Predict(3, 30, 0, 0) == (30, 0, 0), "Standing still: no lead.");
        motion.Sample(1.55, 5000, 0, 0);
        Require(motion.Predict(1.56, 5000, 0, 0) == (5000, 0, 0), "A teleport is not speed.");
        for (int i = 1; i <= 30; i++) motion.Sample(1.55 + i * 0.05, 5000 + i * 0.05 * 500, 0, 0);
        double fast = motion.Predict(3.05, 5750, 0, 0).X - 5750;
        Require(fast > 80 && fast <= 96.001, $"The lead is bounded: {fast}");
    }

    private static void VerifyAdmission()
    {
        // Ten chunks in priority order; the first two are near.
        var loaded = new Dictionary<int, long>();
        var order = Enumerable.Range(0, 10).ToArray();
        var dropped = new List<int>();
        StreamingAdmission<int> Pass(long budget) => new(order, loaded.Values.Sum(), budget, 10,
            key => loaded.GetValueOrDefault(key), key => key < 2, key => { loaded.Remove(key); dropped.Add(key); });
        void Load(StreamingAdmission<int> pass, int key)
        {
            Require(pass.TryAdmit(key), $"Chunk {key} should load.");
            loaded[key] = 10;
        }

        loaded[7] = loaded[8] = loaded[9] = 10;
        var admission = Pass(40);
        Load(admission, 0);
        Require(dropped.Count == 0, "Room left: nothing is dropped.");
        Load(admission, 1);
        Load(admission, 2);
        Require(dropped.SequenceEqual([9, 8]), "The worst chunks give way first.");
        Load(admission, 3);
        Require(dropped.SequenceEqual([9, 8, 7]), "Better chunks are swapped in.");
        Require(!admission.TryAdmit(4) && loaded.Count == 4, "Nothing worse left: stop, never drop a better one.");

        // A second pass over the same state changes nothing: no ping-pong.
        dropped.Clear();
        admission = Pass(40);
        Require(!admission.TryAdmit(4) && dropped.Count == 0, "Stable order, no churn.");

        // Near chunks load however small the budget is, and are never dropped.
        loaded.Clear();
        admission = Pass(0);
        Load(admission, 0);
        Load(admission, 1);
        Require(!admission.TryAdmit(2) && loaded.Count == 2 && dropped.Count == 0, "Near is always loaded.");
        loaded[5] = 10;
        Require(Pass(0).TryAdmit(5), "A rebuild of a loaded chunk needs no room.");

        // The order can be older than the camera: a chunk that is near now stays, wherever it sorted.
        loaded.Clear();
        loaded[8] = loaded[9] = 10;
        var stale = new StreamingAdmission<int>(order, 20, 20, 10, key => loaded.GetValueOrDefault(key),
            key => key == 9, key => loaded.Remove(key));
        Require(stale.TryAdmit(3) && loaded.ContainsKey(9) && !loaded.ContainsKey(8), "A near chunk is never dropped.");
    }

    private static void VerifyDistance()
    {
        var distance = new StreamingDistance();
        long Ring(int radius) => 30;
        Require(!distance.Step(0, 12, false, 0, 100, Ring) && distance.Cap == int.MaxValue, "Unlimited at first.");
        Require(distance.Step(1, 12, true, 100, 100, Ring) && distance.Cap == 11, "One step down.");
        Require(!distance.Step(1.1, 12, true, 100, 100, Ring), "Steps are spaced.");
        double time = 2;
        for (; time < 20; time += 0.5) distance.Step(time, 12, true, 100, 100, Ring);
        Require(distance.Cap == StreamingPolicy.MinimumRadius, "Never below three chunks.");
        Require(!distance.Step(30, 12, false, 70, 100, Ring), "No growth while the next ring does not fit.");
        Require(distance.Step(40, 12, false, 40, 100, Ring) && distance.Cap == 4, "Grows when it fits.");
        for (time = 41; time < 80; time += 1) distance.Step(time, 12, false, 0, 100, Ring);
        Require(distance.Cap == int.MaxValue, "Back to the full distance.");
        distance.Step(100, 12, true, 100, 100, Ring);
        Require(!distance.Step(101, 6, false, 100, 100, Ring) && distance.Cap == 11 &&
            distance.Step(102, 6, false, 0, 100, Ring) && distance.Cap == int.MaxValue,
            "A cap beyond the setting is lifted once there is room.");
        // A ring taken back right after growing makes the next try wait longer.
        distance.Reset();
        distance.Step(0, 12, true, 100, 100, Ring);
        distance.Step(1, 12, true, 100, 100, Ring);
        Require(distance.Cap == 10 && distance.Step(3, 12, false, 0, 100, Ring), "Raised to 11.");
        Require(distance.Step(4, 12, true, 100, 100, Ring), "Taken back.");
        Require(!distance.Step(5.5, 12, false, 0, 100, Ring) && distance.Step(6.5, 12, false, 0, 100, Ring),
            "Backed off.");

        // Five failed tries leave the longest wait. Rings that hold take it back.
        static StreamingDistance Failed(out double now)
        {
            var failed = new StreamingDistance();
            failed.Step(0, 12, true, 100, 100, _ => 30);
            now = 0.5;
            failed.Step(now, 12, true, 100, 100, _ => 30);
            for (int i = 0; i < 5; i++)
            {
                double asked = now;
                while (!failed.Step(now += 0.5, 12, false, 0, 100, _ => 30)) Require(now - asked < 31, "Grows again.");
                failed.Step(now += 0.5, 12, true, 100, 100, _ => 30);
            }
            Require(failed.Cap == 10, "Still limited.");
            return failed;
        }
        var held = Failed(out double start);
        double grown = start;
        while (!held.Step(grown += 0.5, 12, false, 0, 100, Ring)) { }
        Require(grown - start >= 29.5, "The first try after failures waits long.");
        double next = grown;
        while (!held.Step(next += 0.5, 12, false, 0, 100, Ring)) { }
        Require(next - grown <= 5.5, $"A ring that held shortens the wait, not {next - grown} s.");

        var raised = Failed(out start);
        raised.ResetWait();
        Require(raised.Step(start + 1, 12, false, 0, 100, Ring) && raised.Cap == 11, "More memory: at once.");
    }

    private static void VerifyFarOnly()
    {
        // Camera at the origin, switch distance 100: far data is enough beyond 132 blocks.
        static bool Far(int chunkX, double leadX = 0, float switchDistance = 100) =>
            StreamingPolicy.IsFarOnly(chunkX, 0, 0, 1, 1, 1, leadX, 0, 0, switchDistance);
        Require(!Far(0) && !Far(6) && !Far(8), "Near regions get full data.");
        Require(Far(10) && Far(-12), "Distant regions need far data only.");
        Require(Far(8) == Far(9) && Far(10) == Far(11), "Both chunks of a region agree.");
        Require(!Far(10, leadX: 40), "Full data ahead of the movement, before the camera is there.");
        Require(Far(-12, leadX: 40), "Behind stays far.");
        Require(!Far(30, switchDistance: 0), "Without far meshes everything is built in full.");
        float near = 100 + RegionLod.Hysteresis;
        for (int chunk = 0; chunk < 40; chunk++)
            if (Far(chunk))
                Require(RegionLod.DistanceToRegion(1, 1, 1, chunk >> 1, 0, 0) > near,
                    $"Chunk {chunk}: a far-only region is never one the renderer draws from chunks.");

        var builder = new FarChunkBuilder();
        builder.SetCube(1, 2, 3, 5);
        FarChunk data = builder.Build();
        IndexedChunkMesh farOnly = IndexedChunkMesh.Empty with { FarOnly = true, Far = data };
        Require(!farOnly.IsEmpty && !(IndexedChunkMesh.Empty with { Far = data }).IsEmpty &&
            (IndexedChunkMesh.Empty with { FarOnly = true }).IsEmpty &&
            (IndexedChunkMesh.Empty with { Far = new FarChunk(null, Array.Empty<FarBox>()) }).IsEmpty,
            "Any non-empty far snapshot keeps a faceless chunk; empty far data does not.");

        var again = new FarChunkBuilder();
        again.SetCube(1, 2, 3, 5);
        Require(data.Same(again.Build()), "Same blocks, same far mesh.");
        again = new FarChunkBuilder();
        again.SetCube(1, 2, 3, 6);
        Require(!data.Same(again.Build()), "Another material changes the far mesh.");
        again = new FarChunkBuilder();
        again.AddVoxels(1, 2, 3, 0, 0, 0, 16, 8, 16, 5);
        Require(!data.Same(again.Build()), "A slab is not a cube.");
    }

    private static void VerifyWorkers()
    {
        static CpuWorkerScheduler Scheduler(int processors, int recommended, long memory) =>
            new(new CpuHardwareProfile("test", "test", "x64", "x64", processors, memory, memory, recommended, ""));
        const long Gb = 1L << 30;
        Require(Scheduler(4, 1, 6 * Gb).CurrentLimit == 2 && Scheduler(4, 1, 6 * Gb).MaximumLimit == 2,
            "Four logical processors keep two workers.");
        Require(Scheduler(2, 1, 8 * Gb).CurrentLimit == 1, "Two logical processors keep one.");
        CpuWorkerScheduler scheduler = Scheduler(4, 1, 16 * Gb);
        scheduler.SetFixedLimit(1);
        Require(scheduler.CurrentLimit == 2, "A tuned limit of one is raised to the floor.");

        CpuWorkerScheduler wide = Scheduler(16, 4, 32 * Gb);
        wide.SetFixedLimit(4);
        // Spikes while loading (long maximum, short average) are expected.
        for (int i = 0; i < 6; i++) wide.Evaluate(Window(16, 90), backlog: true, 4, interactive: true);
        Require(wide.CurrentLimit == 4, "A load-time spike keeps the workers.");
        for (int i = 0; i < 4; i++) wide.Evaluate(Window(40, 90), backlog: true, 4, interactive: true);
        Require(wide.CurrentLimit < 4, "Lasting pressure while loading still lowers them.");
        for (int i = 0; i < 8; i++) wide.Evaluate(Window(40, 90), backlog: false, 1, interactive: true);
        Require(wide.CurrentLimit == 2, "Pressure never goes below two.");
        wide.NoteIdle();
        Require(wide.CurrentLimit == 4, "Idle brings the workers back.");
    }

    private static PerformancePhaseSnapshot Window(double frameAverage, double frameMaximum) =>
        default(PerformancePhaseSnapshot) with
        {
            FrameIntervalAverageMs = frameAverage, FrameIntervalMaximumMs = frameMaximum, FrameIntervalSamples = 30,
            CpuRenderAverageMs = 2, CpuRenderMaximumMs = 42, CpuRenderSamples = 30, ChunkMeshBuildSamples = 5
        };
}
