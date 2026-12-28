using System.Numerics;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class StartupChunkRegressionDiagnostics
{
    private readonly record struct ResidentChunk(string Region, int Id);

    public static void RunAll()
    {
        ColdStartupWaitsForCompleteAtlas();
        ChunkSourceDataSurvivesSnapshotExpansion();
        CpuMeshContainsEveryExpectedCubeFace();
        AtlasLayoutSurvivesRevisionAndCloneChanges();
        FailedGpuTransactionPreservesPreviousResidency();
        ReusedGpuSlotsNeverRetainOldOwnership();
        EvictedChunksCanBeSafelyReinserted();
        RayOnlyPayloadHitsFromAllSixDirections();
        VisibilityGraphDoesNotHideChunksAfterStartupChanges();
        StartupWorkersPublishOnlyLatestGeneration();
    }

    private static void ColdStartupWaitsForCompleteAtlas()
    {
        for (int uploadedRevision = 0; uploadedRevision < 8; uploadedRevision++)
        for (int currentRevision = 0; currentRevision < 8; currentRevision++)
        for (int uploadedBlocks = 0; uploadedBlocks < 5; uploadedBlocks++)
        for (int currentBlocks = 0; currentBlocks < 5; currentBlocks++)
        {
            bool actual = BlockAtlasReadiness.IsReady(
                uploadInFlight: false,
                uploadedRevision, currentRevision,
                uploadedBlocks, currentBlocks,
                uploadedMaxLayers: 256, currentMaxLayers: 256);
            bool expected = uploadedRevision == currentRevision && uploadedBlocks == currentBlocks;
            Check(actual == expected, "Cold startup admitted chunk work with an incomplete atlas revision or block map.");
        }

        Check(!BlockAtlasReadiness.IsReady(true, 7, 7, 20, 20, 256, 256),
            "An upload still in flight must keep startup chunk work paused.");
        Check(BlockAtlasReadiness.IsReady(false, 7, 7, 20, 20, 256, 256),
            "Matching uploaded atlas state must release startup chunk work.");
        Check(!BlockAtlasReadiness.IsReady(false, 7, 7, 20, 20, 128, 256),
            "A GPU array-layer capability change must invalidate atlas readiness.");
    }

    private static void ChunkSourceDataSurvivesSnapshotExpansion()
    {
        const int originY = 0;
        const int minY = 0;
        const int maxY = 15;
        var random = new Random(0xDADA);
        var columns = new List<ChunkOccupancyColumnSnapshot>();
        var expected = new Dictionary<(int X, int Z), bool[]>();

        for (int z = 0; z < 16; z++)
        for (int x = 0; x < 16; x++)
        {
            bool fallback = random.Next(2) != 0;
            int transitionCount = random.Next(0, 5);
            var transitions = new List<RleSurfaceTransition>();
            int lastY = 0;
            bool below = fallback;
            for (int transition = 0; transition < transitionCount; transition++)
            {
                int y = random.Next(lastY, 17);
                ushort aboveType = random.Next(2) == 0 ? (ushort)0 : (ushort)random.Next(1, 8);
                transitions.Add(new RleSurfaceTransition(y, below ? (ushort)1 : (ushort)0, aboveType));
                below = aboveType != 0;
                lastY = y;
            }

            var column = new ChunkOccupancyColumnSnapshot(x, z, fallback, transitions.ToArray());
            columns.Add(column);
            var reference = new bool[16];
            bool occupied = transitions.Count == 0 ? fallback : transitions[0].BelowType != 0;
            int transitionIndex = 0;
            for (int y = minY; y <= maxY; y++)
            {
                while (transitionIndex < transitions.Count && transitions[transitionIndex].Y <= y)
                {
                    occupied = transitions[transitionIndex].AboveType != 0;
                    transitionIndex++;
                }
                reference[y] = occupied;
            }
            expected[(x, z)] = reference;
        }

        byte[] actual = ChunkOccupancySnapshotBuilder.Build(originY, minY, maxY, columns);
        Check(actual.Length == 18 * 18 * 18, "Chunk source snapshot must include the complete 18-cubed halo.");
        foreach (var (coordinate, reference) in expected)
        for (int y = minY; y <= maxY; y++)
        {
            int index = coordinate.X + 18 * ((y - originY + 1) + 18 * coordinate.Z);
            Check((actual[index] != 0) == reference[y],
                $"Chunk source data changed at column ({coordinate.X},{coordinate.Z}), world Y={y}.");
        }
    }

    private static void CpuMeshContainsEveryExpectedCubeFace()
    {
        BakedBlockShape cube = BakedBlockShape.Cube;
        var placements = new[] { new BakedPlacement(0, 0, 0, 7, cube, null) };
        var vertices = new List<PackedVoxelVertex>();
        BakedChunkMesher.Build(
            placements,
            static (_, _, _) => false,
            static (_, _, _) => null,
            static (_, _, _, _) => 7,
            cullHiddenFaces: true,
            regionOffsetX: 0,
            regionOffsetY: 0,
            regionOffsetZ: 0,
            vertices,
            CancellationToken.None);

        Check(vertices.Count == cube.Quads.Length * 4,
            $"A single exposed cube must emit four vertices per face; expected {cube.Quads.Length * 4}, got {vertices.Count}.");
        Check(vertices.Count % 4 == 0, "CPU chunk geometry must contain complete quads.");
        Check(vertices.Select(vertex => vertex.Normal).Distinct().Count() == 6,
            "A fully exposed cube must retain all six face orientations.");
        Check(vertices.All(vertex => vertex.Layer is >= 7 and <= 9),
            "Mesh construction must preserve the source block's top/bottom/side atlas layers.");
    }

    private static void AtlasLayoutSurvivesRevisionAndCloneChanges()
    {
        static AtlasBlockTextures Block(string id, byte seed, string? fallback = null, bool optional = false) =>
            new(id, fallback, [seed, (byte)(seed + 1)], [(byte)(seed + 2)], [(byte)(seed + 3)], optional);

        var layout = new AtlasLayoutRegistry();
        var bases = new Dictionary<string, int>();
        AtlasBlockTextures a = Block("stone", 10);
        AtlasBlockTextures b = Block("grass", 20);
        Check(!layout.Update([a], 6, bases) && bases["stone"] == 0,
            "The first atlas build must place the initial block at layer base zero.");
        byte[] originalTop = layout.Layers()[0];

        Check(!layout.Update([a, b], 6, bases),
            "Adding a new block in unused atlas capacity must not move existing slots.");
        Check(bases["stone"] == 0 && bases["grass"] == AtlasLayoutRegistry.LayersPerSlot,
            "A new atlas block must receive a distinct stable slot.");

        AtlasLayoutRegistry clone = layout.Clone();
        AtlasBlockTextures changedStone = Block("stone", 40);
        clone.Update([changedStone, b], 6, new Dictionary<string, int>());
        Check(ReferenceEquals(layout.Layers()[0], originalTop),
            "Changing a cloned atlas layout must not mutate the published startup atlas.");
        Check(layout.Layers().Count == 6,
            "The original atlas layout must retain its published layer count.");

        AtlasBlockTextures fallback = Block("cracked-stone", 60, "stone");
        Check(!layout.Update([a, b, fallback], 6, bases) && bases["cracked-stone"] == bases["stone"],
            "When capacity is exhausted, a required block must use its declared fallback mapping.");
    }

    private static void FailedGpuTransactionPreservesPreviousResidency()
    {
        var ranges = new GpuRangeAllocator(256);
        Check(ranges.TryAllocate(64, out int previousOffset), "Initial resident GPU range allocation failed.");
        Check(ranges.TryAllocate(80, out int stagedOffset), "Replacement GPU range could not be staged.");
        var released = new List<int>();

        bool failed = false;
        try
        {
            GpuObjectPairTransaction.Create(
                static () => 11,
                static () => 22,
                static (_, _) => throw new InvalidOperationException("Injected GPU initialization failure."),
                _ => released.Add(11),
                _ => { released.Add(22); ranges.Free(stagedOffset, 80); });
        }
        catch (InvalidOperationException) { failed = true; }

        Check(failed && released.SequenceEqual([22, 11]),
            "A failed replacement must release staged GPU resources in reverse acquisition order.");
        Check(ranges.Used == 64 &&
            ranges.AllocatedRanges.Any(range => range.Key == previousOffset && range.Value == 64),
            "A failed GPU upload must preserve the previously displayed chunk allocation.");
        Check(!ranges.AllocatedRanges.Any(range => range.Key == stagedOffset),
            "A failed GPU upload must not leave a staged range resident.");
    }

    private static void ReusedGpuSlotsNeverRetainOldOwnership()
    {
        var pool = new GpuSlotPool<string>(4, reserved: 1);
        Check(pool.TryAcquire("shape-old", out int oldSlot, out bool oldIsNew) && oldIsNew,
            "Initial ray shape slot allocation failed.");
        Check(pool.TryAcquire("shape-old", out int sharedSlot, out bool sharedIsNew) &&
            !sharedIsNew && sharedSlot == oldSlot,
            "Repeated shape content must share its slot while increasing references.");
        Check(!pool.Release("shape-old") && pool.References("shape-old") == 1,
            "Evicting one of two users must preserve the shared shape slot.");
        Check(pool.Release("shape-old") && !pool.TryGetSlot("shape-old", out _) && pool.FreeCount == 3,
            "Evicting the final user must release the old shape slot.");
        Check(pool.TryAcquire("shape-new", out int newSlot, out bool newIsNew) && newIsNew && newSlot == oldSlot,
            "A released slot must be reusable by the next chunk.");
        Check(!pool.TryGetSlot("shape-old", out _) && pool.TryGetSlot("shape-new", out int current) &&
            current == newSlot && pool.References("shape-new") == 1,
            "A reused GPU slot must not retain the previous chunk's content ownership.");
    }

    private static void EvictedChunksCanBeSafelyReinserted()
    {
        var residents = new List<ResidentChunk>
        {
            new("region-a", 1), new("region-a", 2), new("region-b", 3)
        };
        Check(ResidentRegionRangeRules.IsValid(0, 2, residents, "region-a", static entry => entry.Region),
            "The initial resident range must resolve to its owning region.");
        Check(!ResidentRegionRangeRules.IsValid(0, 3, residents, "region-a", static entry => entry.Region),
            "A draw range spanning a neighboring region must be rejected.");

        residents.RemoveAt(0);
        Check(!ResidentRegionRangeRules.IsValid(0, 2, residents, "region-a", static entry => entry.Region),
            "A stale range must not remain valid after its first resident chunk is evicted.");
        residents.Insert(0, new ResidentChunk("region-a", 4));
        Check(ResidentRegionRangeRules.IsValid(0, 1, residents, "region-a", static entry => entry.Region) &&
            residents[0].Id == 4,
            "A newly uploaded chunk must be drawable after its evicted slot is reinserted.");
        Check(ResidentRegionRangeRules.IsValid(1, 1, residents, "region-a", static entry => entry.Region) == false,
            "The post-eviction range must not include a neighboring region.");
    }

    private static void RayOnlyPayloadHitsFromAllSixDirections()
    {
        var occupancy = new bool[RayShapeData.VoxelCount];
        occupancy[8 + 16 * (8 + 16 * 8)] = true;
        RayShapeData shape = RayShapeData.FromOccupancy(occupancy)!;
        var builder = new RayChunkVolume.Builder();
        builder.SetShape(0, 0, 0, shape, layerBase: 17);
        RayChunkVolume volume = builder.Build() ??
            throw new InvalidOperationException("A ray-only chunk with one occupied voxel produced no volume.");

        var cases = new[]
        {
            (new Vector3(-10, 8.5f, 8.5f), Vector3.UnitX),
            (new Vector3(20, 8.5f, 8.5f), -Vector3.UnitX),
            (new Vector3(8.5f, -10, 8.5f), Vector3.UnitY),
            (new Vector3(8.5f, 20, 8.5f), -Vector3.UnitY),
            (new Vector3(8.5f, 8.5f, -10), Vector3.UnitZ),
            (new Vector3(8.5f, 8.5f, 20), -Vector3.UnitZ)
        };
        foreach ((Vector3 origin, Vector3 direction) in cases)
        {
            Check(RayVolumeTraversal.Trace(volume, origin, direction, out RayVolumeHit hit),
                $"Ray-only geometry was not hittable from origin {origin}.");
            Check((hit.X, hit.Y, hit.Z) == (8, 8, 8) && hit.LayerBase == 17,
                $"Ray traversal returned the wrong voxel or atlas layer from origin {origin}.");
        }

        Check(!RayVolumeTraversal.Trace(volume, new Vector3(-10, 1.5f, 1.5f), Vector3.UnitX, out _),
            "A ray missing the only occupied voxel must not report a hit.");
    }

    private static void VisibilityGraphDoesNotHideChunksAfterStartupChanges()
    {
        var graph = new ChunkVisibilityGraph();
        for (int y = -1; y <= 1; y++)
        for (int z = -1; z <= 1; z++)
            graph.Set((1, y, z), 0);

        Check(graph.Update((0, 0, 0), (-3, -1, -1), (3, 1, 1)),
            "The initial startup visibility graph must compute.");
        Check(graph.IsVisible(1, 0, 0) && !graph.IsVisible(2, 0, 0),
            "The test wall must hide only chunks behind its opaque plane.");

        graph.Set((1, 0, 0), ChunkVisibilityGraph.AllConnected);
        Check(graph.Update((0, 0, 0), (-3, -1, -1), (3, 1, 1)) &&
            graph.IsVisible(2, 0, 0),
            "A chunk update opening a wall must reveal the previously hidden region.");

        Check(graph.Update((10, 0, 0), (-3, -1, -1), (3, 1, 1)) &&
            graph.IsVisible(-3, 0, 0) && graph.IsVisible(3, 0, 0),
            "Moving the camera outside the visibility box must reseed visibility from the correct boundary.");
        Check(graph.Update((10, 0, 0), (-3, -1, -1), (3, 1, 1), enabled: false) &&
            graph.IsVisible(2, 0, 0),
            "Disabling cave culling must restore visibility for every chunk.");
    }

    private static void StartupWorkersPublishOnlyLatestGeneration()
    {
        const int chunkCount = 24;
        const int generationsPerChunk = 12;
        var tracker = new ChunkBuildVersionTracker<int>();
        var releases = new TaskCompletionSource<bool>[chunkCount, generationsPerChunk];
        var work = new List<Task<(int Chunk, int Generation, bool Current)>>();

        for (int chunk = 0; chunk < chunkCount; chunk++)
        for (int generation = 0; generation < generationsPerChunk; generation++)
        {
            long version = tracker.Advance(chunk);
            releases[chunk, generation] = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            int capturedChunk = chunk;
            int capturedGeneration = generation;
            TaskCompletionSource<bool> gate = releases[chunk, generation];
            work.Add(Task.Run(async () =>
            {
                await gate.Task.ConfigureAwait(false);
                return (capturedChunk, capturedGeneration, tracker.IsCurrent(capturedChunk, version));
            }));
        }

        for (int generation = generationsPerChunk - 1; generation >= 0; generation--)
        for (int chunk = chunkCount - 1; chunk >= 0; chunk--)
            releases[chunk, generation].TrySetResult(true);

        Task.WhenAll(work).GetAwaiter().GetResult();
        var completed = work.Select(task => task.Result).ToArray();
        foreach (IGrouping<int, (int Chunk, int Generation, bool Current)> group in completed.GroupBy(item => item.Chunk))
        {
            Check(group.Count(item => item.Current) == 1 &&
                group.Single(item => item.Current).Generation == generationsPerChunk - 1,
                $"Chunk {group.Key} published an older startup build after a newer generation was admitted.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
