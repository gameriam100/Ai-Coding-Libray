namespace VoxelForge.Native;

internal static class Program
{
    private static int Main()
    {
        try
        {
            NewEngineFoundationDiagnostics.RunAll();
            NewEnginePayloadDiagnostics.RunAll();
            NewEngineRegionDiagnostics.RunAll();
            NewEngineRepresentationDiagnostics.RunAll();
            NewEngineEditServiceDiagnostics.RunAll();
            NewEngineModelPipelineDiagnostics.RunAll();
            NewEngineModelBuilderDiagnostics.RunAll();
            NewEngineRenderDistanceBudgetDiagnostics.RunAll();
            NewEngineHostingDiagnostics.RunAll();
            BlockAtlasReadinessDiagnostics.RunAll();
            ChunkLifecycleRecorderDiagnostics.RunAll();
            NewEngineChunkMaterializationDiagnostics.RunAll();
            Console.WriteLine("PASS: new engine canonical cells, custom shapes, uniform/repeated microvoxels, immutable snapshots, and revision invalidation completed.");
            Console.WriteLine("PASS: bounded model tile snapshots and region revision invalidation completed.");
            Console.WriteLine("PASS: model-to-chunk state transitions, conversion staleness, and finite edit reach completed.");
            Console.WriteLine("PASS: model-only edit refusal, atomic batch validation, and finite-range edit transactions completed.");
            Console.WriteLine("PASS: bounded region model worker rejects stale revisions and publishes current model data.");
            Console.WriteLine("PASS: solid-block model meshes remove internal chunk/tile faces and reject unsupported payloads explicitly.");
            Console.WriteLine("PASS: resource-aware render distance reserves GPU/RAM headroom, rate-limits far tiles, and backs off on allocation failures.");
            Console.WriteLine("PASS: nearby chunk materialization uses the near-resource admission and queue limits.");
            Console.WriteLine("PASS: new engine chunk addressing, authoritative voxel edits, immutable snapshots, and concurrent writes completed.");

            foreach (RleStorageDiagnosticResult result in RleVoxelStorageDiagnostics.RunAll(CancellationToken.None))
            {
                Console.WriteLine($"{result.Name}");
                Console.WriteLine($"  Average: {result.AverageMilliseconds:0.00} ms");
                Console.WriteLine($"  Allocated: {result.AverageAllocatedBytes:N0} bytes");
                Console.WriteLine($"  Output: {result.OutputCount:N0} {result.OutputLabel}");
                Console.WriteLine($"  Iterations: {result.Iterations:N0}");
            }

            BoundedEditHistoryDiagnostics.RunAll();
            VolumeGenerationPreflightDiagnostics.RunAll();
            MicroVoxelRegionStoreDiagnostics.RunAll();
            MicroVoxelRegionPersistenceDiagnostics.RunAll();
            VolumeGenerationCoordinatorDiagnostics.RunAll();
            VolumeGenerationScaleDiagnostics.RunAll();
            CollisionOccupancyMapDiagnostics.RunAll();
            HierarchicalVoxelChunkDiagnostics.RunAll();
            Console.WriteLine("PASS: hierarchical 64/8/2/1 occupancy, signed addressing, immutable snapshots, dirty bounds, and material copies completed.");
            HierarchicalVoxelWorldStoreDiagnostics.RunAll();
            Console.WriteLine("PASS: lazy multi-resolution world hydration, canonical mutation batches, layer invalidation, and immutable dirty snapshots completed.");
            HierarchicalVoxelCollisionProjectionDiagnostics.RunAll();
            Console.WriteLine("PASS: canonical whole-block and microvoxel mutations synchronize the atomic player-collision projections.");
            ChunkRangeMathDiagnostics.RunAll();
            ChunkRegionMathDiagnostics.RunAll();
            Console.WriteLine("PASS: signed chunk-to-region floor division, including int.MinValue, completed.");
            CustomShapeCollisionMapDiagnostics.RunAll();
            IndexedChunkMeshDiagnostics.RunAll();
            BakedChunkMesherDiagnostics.RunAll();
            VoxelFaceWindingDiagnostics.RunAll();
            PackedVoxelVertexDiagnostics.RunAll();
            GpuRangeAllocatorDiagnostics.RunAll();
            ResidentRegionRangeDiagnostics.RunAll();
            ResidentRegionRangeIndexDiagnostics.RunAll();
            ChunkSubmissionBatchPolicyDiagnostics.RunAll();
            ChunkViewCullingPolicyDiagnostics.RunAll();
            // Extra retention-ring and predicted look-ahead policy tests were retired with that feature.
            GpuObjectPairTransactionDiagnostics.RunAll();
            Console.WriteLine("PASS: paired GPU resource allocation, initialization, and partial-failure cleanup completed.");
            Console.WriteLine("PASS: incremental resident-region insert/remove index matches full rebuilds.");
            Console.WriteLine("PASS: resident-region range bounds, identity, and remove/reinsert checks completed.");
            ChunkVisibilityCandidateDiagnostics.RunAll();
            VoxelRegionTrackingDiagnostics.RunAll();
            WorldPersistenceDiagnostics.RunAll();
            BinaryProjectArchiveDiagnostics.RunAll();
            RleChunkIndexDiagnostics.RunAll();
            ChunkOccupancySnapshotDiagnostics.RunAll();
            ChunkOccupancyRulesDiagnostics.RunAll();
            ChunkDistanceMathDiagnostics.RunAll();
            Console.WriteLine("PASS: overflow-safe chunk priority sorting, movement thresholds, and center-distance math completed.");
            Console.WriteLine("PASS: six-face grouped-ray occlusion and one-cell occupancy halo boundaries completed.");
            MicroVoxelRayPayloadDiagnostics.RunAll();
            Console.WriteLine("PASS: ray payload retry coalescing, invalidation, and upload-budget scheduling completed.");
            ChunkBuildVersionTrackerDiagnostics.RunAll();
            PerformancePhaseCollectorDiagnostics.RunAll();
            FrameRatePacingDiagnostics.RunAll();
            BuildingInteractionDiagnostics.RunAll();
            PlayerInputBufferDiagnostics.RunAll();
            PlayerMovementDiagnostics.RunAll();
            Console.WriteLine("PASS: deterministic first-person movement, creative controls, restart pose handoff, key-release gating, and full/micro/custom collision sweeps completed.");
            Console.WriteLine("PASS: first-person hold-repeat gating, viewport clip watchdog, and mouse-input checks completed.");
            Console.WriteLine("PASS: atomic mouse-delta accumulation, clearing, and concurrent input checks completed.");
            Console.WriteLine("PASS: signed collision occupancy, six-face winding, packed mesh, GPU range, and chunk visibility checks completed.");
            RegressionSuiteAttribute.RunDiscovered();
            Console.WriteLine("PASS: all storage and mesh regression checks completed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("FAIL: " + exception);
            return 1;
        }
    }
}
