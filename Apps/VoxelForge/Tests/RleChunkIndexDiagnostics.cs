namespace VoxelForge.Native;

internal static class RleChunkIndexDiagnostics
{
    public static void RunAll()
    {
        VerifySpanSplittingAndMerging();
        VerifyNegativeChunkCoordinates();
        VerifyChunkBoundaryEdits();
        VerifyChunkRemovalAndReplacement();
        VerifySparseRegionColumnEnumeration();
        VerifyOccupiedSpanCaptureAndMutation();
        VerifyCloneAnswersHeights();
        Console.WriteLine("PASS: RLE span splitting/merging, negative chunk indexing, sparse region queries, occupied vertical spans, and mutation-safe clearing.");
    }

    // The copy drops the height cache; what it answers must not change.
    private static void VerifyCloneAnswersHeights()
    {
        var storage = new RleVoxelStorage();
        storage.SetVoxelSpan(3, -5, 0, 9, 2);
        if (storage.GetSurfaceHeight(3, -5, 256) != 8)
            throw new InvalidDataException("A column reported the wrong height.");

        RleVoxelStorage clone = storage.Clone();
        storage.SetVoxelSpan(3, -5, 9, 5, 2);
        if (clone.GetSurfaceHeight(3, -5, 256) != 8 || storage.GetSurfaceHeight(3, -5, 256) != 13)
            throw new InvalidDataException("A copy lost or shared a column height.");
    }

    private static void VerifySpanSplittingAndMerging()
    {
        var storage = new RleVoxelStorage();
        if (storage.SetVoxelSpan(-1, 32, 250, 20, 4) != 20)
            throw new InvalidDataException("A span crossing a vertical section boundary reported the wrong change count.");

        IReadOnlyList<RleChunkSnapshot> snapshots = storage.CaptureDirtyChunkSnapshots(includeAll: true);
        if (snapshots.Count != 2)
            throw new InvalidDataException("A vertical span crossing Y=256 was not split into two chunk sections.");

        RleChunkSnapshot lower = FindSnapshot(snapshots, -1, 0, 1);
        RleChunkSnapshot upper = FindSnapshot(snapshots, -1, 1, 1);
        if (lower.Spans.Length != 1 || lower.Spans[0] != new RleVoxelSpan(-1, 32, 250, 6, 4))
            throw new InvalidDataException("The lower section contains an incorrectly clipped span.");
        if (upper.Spans.Length != 1 || upper.Spans[0] != new RleVoxelSpan(-1, 32, 256, 14, 4))
            throw new InvalidDataException("The upper section contains an incorrectly clipped span.");

        var runs = new RleVoxelStorage();
        if (runs.SetVoxelSpan(0, 0, 20, 10, 4) != 10 || runs.StoredRunCount != 3)
            throw new InvalidDataException("A contiguous fill did not create the expected air/solid/air runs.");
        if (!runs.SetVoxelType(0, 24, 0, 7) || runs.StoredRunCount != 5)
            throw new InvalidDataException("Replacing an interior voxel did not split its RLE run.");
        if (!runs.SetVoxelType(0, 24, 0, 4) || runs.StoredRunCount != 3)
            throw new InvalidDataException("Restoring a split voxel did not merge adjacent equal-material runs.");
        if (runs.SetVoxelSpan(0, 0, 20, 10, 0) != 10 ||
            runs.StoredRunCount != 0 ||
            runs.AllocatedChunkColumnCount != 0 ||
            runs.StoredVoxelCount != 0)
            throw new InvalidDataException("Removing a complete vertical span did not collapse and release its RLE chunk.");
        if (!runs.Validate(out string error))
            throw new InvalidDataException("Span split/merge sequence left invalid RLE data: " + error);
    }

    private static void VerifyNegativeChunkCoordinates()
    {
        var storage = new RleVoxelStorage();
        var edits = new[]
        {
            new RleStoredVoxel(-1, 0, -1, 1),
            new RleStoredVoxel(-32, 0, -32, 2),
            new RleStoredVoxel(-33, 0, -33, 3),
            new RleStoredVoxel(0, 0, 0, 4)
        };

        if (storage.SetVoxelTypes(edits) != edits.Length)
            throw new InvalidDataException("Negative-coordinate batch edits returned an incorrect change count.");

        IReadOnlyList<RleChunkSnapshot> snapshots = storage.CaptureDirtyChunkSnapshots(includeAll: true);
        if (snapshots.Count != 3)
            throw new InvalidDataException("Negative coordinates were assigned to incorrect or overlapping chunks.");

        RequireVoxel(storage, -1, 0, -1, 1);
        RequireVoxel(storage, -32, 0, -32, 2);
        RequireVoxel(storage, -33, 0, -33, 3);
        RequireVoxel(storage, 0, 0, 0, 4);
        FindSnapshot(snapshots, -1, 0, -1);
        FindSnapshot(snapshots, -2, 0, -2);
        FindSnapshot(snapshots, 0, 0, 0);

        if (!storage.Validate(out string error))
            throw new InvalidDataException("Negative-coordinate edits left invalid RLE data: " + error);
    }

    private static void VerifyChunkBoundaryEdits()
    {
        var storage = new RleVoxelStorage();
        var edits = new[]
        {
            new RleStoredVoxel(31, 255, 31, 5),
            new RleStoredVoxel(32, 255, 31, 6),
            new RleStoredVoxel(31, 256, 31, 7),
            new RleStoredVoxel(31, 255, 32, 8),
            new RleStoredVoxel(-1, 255, -1, 9),
            new RleStoredVoxel(-1, 256, -1, 10)
        };

        if (storage.SetVoxelTypes(edits) != edits.Length)
            throw new InvalidDataException("Edits across X, Z, or Y chunk boundaries returned an incorrect change count.");

        foreach (RleStoredVoxel edit in edits)
            RequireVoxel(storage, edit.X, edit.Y, edit.Z, edit.VoxelType);

        if (storage.AllocatedChunkColumnCount != 6 || storage.StoredVoxelCount != edits.Length)
            throw new InvalidDataException("Boundary edits allocated an incorrect number of chunk sections.");
        if (!storage.Validate(out string error))
            throw new InvalidDataException("Boundary edits left invalid RLE data: " + error);
    }

    private static void VerifyChunkRemovalAndReplacement()
    {
        var storage = new RleVoxelStorage();
        storage.SetVoxelType(31, 12, 31, 3);
        storage.SetVoxelType(32, 12, 31, 4);
        if (storage.AllocatedChunkColumnCount != 2)
            throw new InvalidDataException("Adjacent X chunks were not indexed separately.");

        if (!storage.SetVoxelType(31, 12, 31, 0) ||
            storage.AllocatedChunkColumnCount != 1 ||
            storage.GetVoxelType(31, 12, 31) != 0 ||
            storage.GetVoxelType(32, 12, 31) != 4)
            throw new InvalidDataException("Removing the final voxel from one chunk damaged its neighboring chunk.");

        if (!storage.SetVoxelType(32, 12, 31, 8) ||
            storage.StoredVoxelCount != 1 ||
            storage.AllocatedChunkColumnCount != 1 ||
            storage.GetVoxelType(32, 12, 31) != 8)
            throw new InvalidDataException("Replacing a voxel changed occupancy or chunk indexing incorrectly.");

        if (!storage.SetVoxelType(32, 12, 31, 0) ||
            storage.AllocatedChunkColumnCount != 0 ||
            storage.StoredVoxelCount != 0)
            throw new InvalidDataException("Removing a chunk's last voxel did not release the chunk index.");

        IReadOnlyList<RleChunkSnapshot> deletions = storage.CaptureDirtyChunkSnapshots(includeAll: false);
        if (deletions.Count != 2 ||
            deletions.Any(snapshot => snapshot.Spans.Length != 0))
            throw new InvalidDataException("Dirty chunk snapshots did not retain empty deletion records for both removed chunks.");

        if (!storage.Validate(out string error))
            throw new InvalidDataException("Chunk removal/replacement left invalid RLE data: " + error);
    }

    private static void VerifySparseRegionColumnEnumeration()
    {
        var storage = new RleVoxelStorage();
        storage.SetVoxelSpan(-33, -33, 255, 6, 1); // Crosses the Y=256 section boundary.
        storage.SetVoxelSpan(-1, -1, 257, 4, 2);
        storage.SetVoxelSpan(-1, -1, 500, 2, 2); // Same X/Z column, outside the selected Y range.
        storage.SetVoxelSpan(-32, -32, 20, 3, 1); // Inside X/Z, outside Y.
        storage.SetVoxelSpan(-34, -1, 257, 1, 1); // Outside the minimum X edge.
        storage.SetVoxelSpan(-1, -34, 257, 1, 1); // Outside the minimum Z edge.
        storage.SetVoxelSpan(0, -1, 257, 1, 1);   // Outside the maximum X edge.
        storage.SetVoxelSpan(-1, 0, 257, 1, 1);   // Outside the maximum Z edge.

        RleVoxelColumnAddress[] actual = storage.EnumerateOccupiedColumnsInRegion(
            -33, -1, 256, 260, -33, -1).ToArray();
        var expected = new HashSet<RleVoxelColumnAddress>
        {
            new(-33, -33),
            new(-1, -1)
        };
        if (actual.Length != expected.Count || !expected.SetEquals(actual))
            throw new InvalidDataException("Sparse region enumeration did not return the unique occupied columns clipped to the requested X/Y/Z bounds.");

        var mutable = new RleVoxelStorage();
        mutable.SetVoxelSpan(-2, -1, 250, 12, 3);
        mutable.SetVoxelSpan(-1, -1, 250, 12, 3);
        mutable.SetVoxelSpan(0, -1, 250, 12, 3);
        int removedColumns = 0;
        foreach (RleVoxelColumnAddress column in mutable.EnumerateOccupiedColumnsInRegion(
            -2, 0, 252, 258, -1, -1))
        {
            if (mutable.SetVoxelSpan(column.X, column.Z, 250, 12, 0) != 12)
                throw new InvalidDataException("Sparse region enumeration returned a column that could not be cleared.");
            removedColumns++;
        }

        if (removedColumns != 3 || mutable.StoredVoxelCount != 0 || mutable.AllocatedChunkColumnCount != 0)
            throw new InvalidDataException("Sparse region enumeration was not stable while its caller removed the returned columns.");
        if (!mutable.Validate(out string mutationError))
            throw new InvalidDataException("Sparse region removal left invalid RLE storage: " + mutationError);
    }

    private static void VerifyOccupiedSpanCaptureAndMutation()
    {
        var storage = new RleVoxelStorage();
        storage.SetVoxelSpan(-1, 4, 250, 10, 1);
        storage.SetVoxelSpan(-1, 4, 280, 3, 2);
        storage.SetVoxelSpan(-1, 4, 600, 4, 3);

        RleVoxelSpan[] clipped = storage.CaptureOccupiedSpansInColumn(-1, 4, 252, 284);
        var expected = new[]
        {
            new RleVoxelSpan(-1, 4, 252, 4, 1),
            new RleVoxelSpan(-1, 4, 256, 4, 1),
            new RleVoxelSpan(-1, 4, 280, 3, 2)
        };
        if (!clipped.SequenceEqual(expected))
            throw new InvalidDataException("Occupied vertical span capture returned incorrect clipping, material, or section-boundary spans.");

        var mutable = new RleVoxelStorage();
        mutable.SetVoxelSpan(-33, -33, 252, 3, 1);
        mutable.SetVoxelSpan(-33, -33, 270, 2, 2);
        mutable.SetVoxelType(-1, 260, -1, 3);
        mutable.SetVoxelType(0, 260, 0, 4);

        int removedSpans = 0;
        foreach (RleVoxelSpan span in mutable.EnumerateOccupiedSpansInRegion(
            -33, 0, 240, 280, -33, 0))
        {
            if (mutable.SetVoxelSpan(span.X, span.Z, span.StartY, span.Length, 0) != span.Length)
                throw new InvalidDataException("An occupied-span snapshot could not be removed during region enumeration.");
            removedSpans++;
        }

        if (removedSpans != 4 || mutable.StoredVoxelCount != 0 || mutable.AllocatedChunkColumnCount != 0)
            throw new InvalidDataException("Mutation-safe occupied-span enumeration skipped spans or left stored voxels behind.");
        if (mutable.EnumerateOccupiedSpansInRegion(-40, 5, 0, 512, -40, 5).Any())
            throw new InvalidDataException("Occupied-span enumeration returned data after the selected region was cleared.");
        if (!mutable.Validate(out string error))
            throw new InvalidDataException("Occupied-span clearing left invalid RLE index state: " + error);
    }

    private static RleChunkSnapshot FindSnapshot(
        IReadOnlyList<RleChunkSnapshot> snapshots, int chunkX, int section, int chunkZ) =>
        snapshots.SingleOrDefault(snapshot =>
            snapshot.X == chunkX && snapshot.Section == section && snapshot.Z == chunkZ)
        ?? throw new InvalidDataException($"Missing chunk snapshot ({chunkX}, {section}, {chunkZ}).");

    private static void RequireVoxel(RleVoxelStorage storage, int x, int y, int z, ushort expected)
    {
        if (storage.GetVoxelType(x, y, z) != expected)
            throw new InvalidDataException($"Voxel lookup failed at ({x}, {y}, {z}).");
    }
}
