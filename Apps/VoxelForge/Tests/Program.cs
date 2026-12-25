namespace VoxelForge.Native;

internal static class Program
{
    private static int Main()
    {
        try
        {
            foreach (RleStorageDiagnosticResult result in RleVoxelStorageDiagnostics.RunAll(CancellationToken.None))
            {
                Console.WriteLine($"{result.Name}");
                Console.WriteLine($"  Average: {result.AverageMilliseconds:0.00} ms");
                Console.WriteLine($"  Allocated: {result.AverageAllocatedBytes:N0} bytes");
                Console.WriteLine($"  Output: {result.OutputCount:N0} {result.OutputLabel}");
                Console.WriteLine($"  Iterations: {result.Iterations:N0}");
            }

            Demo7VoxelWorldDiagnostics.RunAll();
            Console.WriteLine("PASS: Demo 7 packed world snapshots, hierarchical ray traversal, block placement, and removal completed.");
            BoundedEditHistoryDiagnostics.RunAll();
            SelectionEditCommitDiagnostics.RunAll();
            VolumeGenerationPreflightDiagnostics.RunAll();
            MicroVoxelRegionStoreDiagnostics.RunAll();
            MicroVoxelRegionPersistenceDiagnostics.RunAll();
            VolumeGenerationCoordinatorDiagnostics.RunAll();
            VolumeGenerationScaleDiagnostics.RunAll();
            VolumeGenerationCommitScopeDiagnostics.RunAll();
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
            GpuObjectPairTransactionDiagnostics.RunAll();
            Console.WriteLine("PASS: paired GPU resource allocation, initialization, and partial-failure cleanup completed.");
            Console.WriteLine("PASS: incremental resident-region insert/remove index matches full rebuilds.");
            Console.WriteLine("PASS: resident-region range bounds, identity, and remove/reinsert checks completed.");
            ChunkVisibilityCandidateDiagnostics.RunAll();
            VoxelRegionTrackingDiagnostics.RunAll();
            WorldPersistenceDiagnostics.RunAll();
            BinaryProjectArchiveDiagnostics.RunAll();
            RleChunkIndexDiagnostics.RunAll();
            VoxelShapeGeometryCacheDiagnostics.RunAll();
            ChunkOccupancySnapshotDiagnostics.RunAll();
            ChunkOccupancyRulesDiagnostics.RunAll();
            ChunkDistanceMathDiagnostics.RunAll();
            Console.WriteLine("PASS: overflow-safe chunk priority sorting, movement thresholds, and center-distance math completed.");
            Console.WriteLine("PASS: six-face grouped-ray occlusion and one-cell occupancy halo boundaries completed.");
            RayVoxelChunkDataDiagnostics.RunAll();
            MicroVoxelRayPayloadDiagnostics.RunAll();
            HierarchicalMicroVoxelRayPayloadDiagnostics.RunAll();
            PendingRayVoxelUploadQueueDiagnostics.RunAll();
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
