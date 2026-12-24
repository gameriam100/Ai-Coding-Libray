using System.Diagnostics;
using System.IO;

namespace VoxelForge.Native;

internal sealed record RleStorageDiagnosticResult(
    string Name,
    double AverageMilliseconds,
    long AverageAllocatedBytes,
    int OutputCount,
    string OutputLabel,
    int Iterations);

internal static class RleVoxelStorageDiagnostics
{
    private const int MixedOperationCount = 20_000;

    public static IReadOnlyList<RleStorageDiagnosticResult> RunAll(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return
        [
            RunRegressionTests(cancellationToken),
            MeasureSparseRegionColumnEnumeration(cancellationToken),
            MeasureSparseVerticalSpanEnumeration(cancellationToken),
            MeasureRleVerticalFill(cancellationToken),
            MeasureDictionaryVerticalFill(cancellationToken)
        ];
    }

    private static RleStorageDiagnosticResult RunRegressionTests(CancellationToken cancellationToken)
    {
        long storageElapsedTicks = 0;
        long storageAllocatedBytes = 0;
        VerifyDirtyChunkTracking();
        var storage = new RleVoxelStorage();
        var reference = new Dictionary<(int X, int Y, int Z), ushort>();
        var random = new Random(0x51EED);

        for (int operation = 0; operation < MixedOperationCount; operation++)
        {
            if ((operation & 127) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            int x = random.Next(-40, 41);
            int z = random.Next(-40, 41);
            int y = random.Next(-3, 901);
            ushort type = (ushort)random.Next(0, 9);

            switch (operation % 3)
            {
                case 0:
                {
                    bool expectedChanged = y >= 0 && GetExpected(reference, x, y, z) != type;
                    long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                    long operationStart = Stopwatch.GetTimestamp();
                    bool actualChanged = storage.SetVoxelType(x, y, z, type);
                    storageElapsedTicks += Stopwatch.GetTimestamp() - operationStart;
                    storageAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocationStart;
                    if (actualChanged != expectedChanged)
                        throw new InvalidDataException("Single-voxel write returned an incorrect changed flag.");
                    if (y >= 0) SetExpected(reference, x, y, z, type);
                    break;
                }
                case 1:
                {
                    int updateCount = random.Next(1, 13);
                    var updates = new List<RleStoredVoxel>(updateCount);
                    var finalUpdates = new Dictionary<(int X, int Y, int Z), ushort>();
                    for (int index = 0; index < updateCount; index++)
                    {
                        int updateY = random.Next(-2, 901);
                        int updateX = random.Next(-40, 41);
                        int updateZ = random.Next(-40, 41);
                        ushort updateType = (ushort)random.Next(0, 9);
                        updates.Add(new RleStoredVoxel(updateX, updateY, updateZ, updateType));
                        if (updateY >= 0)
                            finalUpdates[(updateX, updateY, updateZ)] = updateType;
                    }

                    int expectedChanged = 0;
                    foreach (KeyValuePair<(int X, int Y, int Z), ushort> update in finalUpdates)
                    {
                        var key = update.Key;
                        if (GetExpected(reference, key.X, key.Y, key.Z) != update.Value)
                            expectedChanged++;
                    }

                    long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                    long operationStart = Stopwatch.GetTimestamp();
                    int actualChanged = storage.SetVoxelTypes(updates);
                    storageElapsedTicks += Stopwatch.GetTimestamp() - operationStart;
                    storageAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocationStart;
                    if (actualChanged != expectedChanged)
                        throw new InvalidDataException("Batch write returned an incorrect changed count.");
                    foreach (KeyValuePair<(int X, int Y, int Z), ushort> update in finalUpdates)
                        SetExpected(reference, update.Key.X, update.Key.Y, update.Key.Z, update.Value);
                    break;
                }
                default:
                {
                    int startY = random.Next(0, 821);
                    int length = random.Next(1, 181);
                    int expectedChanged = 0;
                    for (int spanY = startY; spanY < startY + length; spanY++)
                    {
                        if (GetExpected(reference, x, spanY, z) != type)
                            expectedChanged++;
                        SetExpected(reference, x, spanY, z, type);
                    }

                    long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                    long operationStart = Stopwatch.GetTimestamp();
                    int actualChanged = storage.SetVoxelSpan(x, z, startY, length, type);
                    storageElapsedTicks += Stopwatch.GetTimestamp() - operationStart;
                    storageAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocationStart;
                    if (actualChanged != expectedChanged)
                        throw new InvalidDataException("Vertical span returned an incorrect changed count.");
                    break;
                }
            }

            if ((operation & 127) == 0)
            {
                if (!storage.Validate(out string error))
                    throw new InvalidDataException("RLE validation failed during randomized edits: " + error);
                if (storage.StoredVoxelCount != reference.Count)
                    throw new InvalidDataException("RLE voxel count differs from the reference model.");
                for (int sample = 0; sample < 12; sample++)
                {
                    int sampleX = random.Next(-42, 43);
                    int sampleY = random.Next(0, 1_001);
                    int sampleZ = random.Next(-42, 43);
                    if (storage.GetVoxelType(sampleX, sampleY, sampleZ) != GetExpected(reference, sampleX, sampleY, sampleZ))
                        throw new InvalidDataException("Randomized voxel lookup differs from the reference model.");
                }
            }
        }

        VerifyEnumeration(storage, reference);
        VerifySpanEnumeration(storage, reference);
        VerifySparseRegionQueries(storage, reference, random, cancellationToken);
        VerifyOccupiedSpanQueries(storage, reference, random, cancellationToken);
        VerifyHeightsAndTransitions(storage, reference, random, cancellationToken);

        const int cacheX = -41;
        const int cacheZ = 41;
        int cachedHeight = storage.GetSurfaceHeight(cacheX, cacheZ, 1_200);
        storage.SetVoxelType(cacheX, 1_000, cacheZ, 17);
        SetExpected(reference, cacheX, 1_000, cacheZ, 17);
        if (storage.GetSurfaceHeight(cacheX, cacheZ, 1_200) != 1_000)
            throw new InvalidDataException("Surface-height cache was not invalidated after adding a higher voxel.");
        storage.SetVoxelType(cacheX, 1_000, cacheZ, 0);
        SetExpected(reference, cacheX, 1_000, cacheZ, 0);
        if (storage.GetSurfaceHeight(cacheX, cacheZ, 1_200) != cachedHeight)
            throw new InvalidDataException("Surface-height cache was not invalidated after removing the highest voxel.");

        storage.SetBiomeValue(cacheX, cacheZ, 73);
        RleVoxelStorage clone = storage.Clone();
        if (!clone.TryGetBiomeValue(cacheX, cacheZ, out ushort biomeId) || biomeId != 73)
            throw new InvalidDataException("Cloning did not preserve column biome metadata.");
        if (clone.StoredVoxelCount != storage.StoredVoxelCount)
            throw new InvalidDataException("Cloning did not preserve the stored voxel count.");
        VerifySparseRegionQueries(clone, reference, new Random(0xC10E), cancellationToken);
        VerifyOccupiedSpanQueries(clone, reference, new Random(0xC10F), cancellationToken);

        clone.SetVoxelType(cacheX, 1_101, cacheZ, 21);
        if (storage.GetVoxelType(cacheX, 1_101, cacheZ) != 0)
            throw new InvalidDataException("Cloned storage shares mutable voxel data with its source.");
        var cloneReference = new Dictionary<(int X, int Y, int Z), ushort>(reference);
        SetExpected(cloneReference, cacheX, 1_101, cacheZ, 21);
        VerifySparseRegionQueries(clone, cloneReference, new Random(0xC110), cancellationToken);
        VerifyOccupiedSpanQueries(clone, cloneReference, new Random(0xC111), cancellationToken);

        var copied = new RleVoxelStorage();
        copied.CopyFrom(clone);
        if (copied.StoredVoxelCount != clone.StoredVoxelCount)
            throw new InvalidDataException("CopyFrom did not preserve the stored voxel count.");
        if (!copied.Validate(out string copyError))
            throw new InvalidDataException("CopyFrom did not preserve valid voxel data: " + copyError);
        if (copied.GetVoxelType(cacheX, 1_101, cacheZ) != 21)
            throw new InvalidDataException("CopyFrom lost a voxel in a higher section.");
        VerifySparseRegionQueries(copied, cloneReference, new Random(0xC0F1), cancellationToken);
        VerifyOccupiedSpanQueries(copied, cloneReference, new Random(0xC0F2), cancellationToken);

        copied.Clear();
        if (copied.StoredVoxelCount != 0 || copied.AllocatedChunkColumnCount != 0)
            throw new InvalidDataException("Clear did not reset RLE storage counts.");
        if (!copied.Validate(out string clearError))
            throw new InvalidDataException("Clear left invalid RLE storage: " + clearError);
        if (copied.GetSurfaceHeight(cacheX, cacheZ, 1_200) != -1)
            throw new InvalidDataException("Cleared storage returned a non-empty surface height.");
        if (copied.EnumerateOccupiedColumnsInRegion(-100, 100, 0, 1_200, -100, 100).Any())
            throw new InvalidDataException("Clearing copied storage left stale horizontal-index entries.");

        double storageMilliseconds = storageElapsedTicks * 1000.0 / Stopwatch.Frequency;
        return new RleStorageDiagnosticResult(
            $"RLE storage writes: {MixedOperationCount:N0} mixed operations (storage calls only)",
            storageMilliseconds, storageAllocatedBytes, checked((int)storage.StoredVoxelCount), "voxels", 1);
    }

    private static void VerifyDirtyChunkTracking()
    {
        var storage = new RleVoxelStorage();
        storage.SetVoxelType(1, 1, 1, 5);
        IReadOnlyList<RleChunkSnapshot> initial = storage.CaptureDirtyChunkSnapshots(includeAll: false);
        if (initial.Count != 1 || initial[0].Spans.Length == 0)
            throw new InvalidDataException("A voxel edit did not produce a dirty chunk snapshot.");
        storage.AcknowledgeDirtyChunkSnapshots(initial);
        if (storage.CaptureDirtyChunkSnapshots(includeAll: false).Count != 0)
            throw new InvalidDataException("Acknowledging an unchanged chunk did not clear its dirty state.");

        storage.SetVoxelType(33, 1, 1, 6);
        IReadOnlyList<RleChunkSnapshot> stale = storage.CaptureDirtyChunkSnapshots(includeAll: false);
        storage.SetVoxelType(34, 1, 1, 6);
        storage.AcknowledgeDirtyChunkSnapshots(stale);
        if (storage.CaptureDirtyChunkSnapshots(includeAll: false).Count != 1)
            throw new InvalidDataException("A stale autosave snapshot cleared a chunk that changed during the save.");

        storage.SetVoxelType(33, 1, 1, 0);
        storage.SetVoxelType(34, 1, 1, 0);
        IReadOnlyList<RleChunkSnapshot> deletion = storage.CaptureDirtyChunkSnapshots(includeAll: false);
        if (deletion.Count != 1 || deletion[0].Spans.Length != 0)
            throw new InvalidDataException("Removing a chunk's final voxels did not produce a deletion snapshot.");
        storage.AcknowledgeDirtyChunkSnapshots(deletion);
        if (storage.CaptureDirtyChunkSnapshots(includeAll: false).Count != 0)
            throw new InvalidDataException("Acknowledging a chunk deletion did not clear its dirty state.");
    }

    private static void VerifyEnumeration(
        RleVoxelStorage storage, Dictionary<(int X, int Y, int Z), ushort> reference)
    {
        if (!storage.Validate(out string error))
            throw new InvalidDataException("RLE validation failed after randomized edits: " + error);
        if (storage.StoredVoxelCount != reference.Count)
            throw new InvalidDataException("RLE stored voxel count does not match the reference model.");

        var enumerated = new Dictionary<(int X, int Y, int Z), ushort>();
        foreach (RleStoredVoxel voxel in storage.EnumerateVoxels())
        {
            if (!enumerated.TryAdd((voxel.X, voxel.Y, voxel.Z), voxel.VoxelType))
                throw new InvalidDataException("RLE enumeration returned a duplicate voxel.");
        }

        if (enumerated.Count != reference.Count)
            throw new InvalidDataException("RLE enumeration returned an incorrect number of voxels.");
        foreach (KeyValuePair<(int X, int Y, int Z), ushort> pair in reference)
        {
            if (!enumerated.TryGetValue(pair.Key, out ushort type) || type != pair.Value)
                throw new InvalidDataException("RLE enumeration differs from the reference model.");
        }
    }

    private static void VerifySparseRegionQueries(
        RleVoxelStorage storage,
        Dictionary<(int X, int Y, int Z), ushort> reference,
        Random random,
        CancellationToken cancellationToken)
    {
        for (int sample = 0; sample < 96; sample++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int minX = random.Next(-48, 40);
            int maxX = minX + random.Next(0, 18);
            int minZ = random.Next(-48, 40);
            int maxZ = minZ + random.Next(0, 18);
            int minY = random.Next(-10, 860);
            int maxYExclusive = minY + random.Next(1, 180);

            var expected = reference.Keys
                .Where(cell => cell.X >= minX && cell.X <= maxX &&
                               cell.Z >= minZ && cell.Z <= maxZ &&
                               cell.Y >= minY && cell.Y < maxYExclusive)
                .Select(cell => new RleVoxelColumnAddress(cell.X, cell.Z))
                .ToHashSet();
            var actual = storage.EnumerateOccupiedColumnsInRegion(
                    minX, maxX, minY, maxYExclusive, minZ, maxZ)
                .ToHashSet();

            if (!expected.SetEquals(actual))
                throw new InvalidDataException("Sparse RLE region query differs from the reference model for a randomized X/Y/Z selection.");
        }
    }

    private static void VerifyOccupiedSpanQueries(
        RleVoxelStorage storage,
        Dictionary<(int X, int Y, int Z), ushort> reference,
        Random random,
        CancellationToken cancellationToken)
    {
        var occupiedCells = reference.Keys.ToArray();
        if (occupiedCells.Length == 0)
            return;

        for (int sample = 0; sample < 96; sample++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = occupiedCells[random.Next(occupiedCells.Length)];
            int x = selected.X;
            int z = selected.Z;
            int minY = Math.Max(-10, selected.Y - random.Next(0, 90));
            int maxYExclusive = selected.Y + random.Next(1, 90);

            var expected = reference
                .Where(pair => pair.Key.X == x && pair.Key.Z == z &&
                               pair.Key.Y >= minY && pair.Key.Y < maxYExclusive)
                .ToDictionary(pair => pair.Key.Y, pair => pair.Value);
            var actual = new Dictionary<int, ushort>();
            foreach (RleVoxelSpan span in storage.CaptureOccupiedSpansInColumn(x, z, minY, maxYExclusive))
            {
                if (span.X != x || span.Z != z || span.Length <= 0 || span.VoxelType == 0)
                    throw new InvalidDataException("Occupied vertical span capture returned an invalid span address or range.");
                for (int y = span.StartY; y < checked(span.StartY + span.Length); y++)
                {
                    if (!actual.TryAdd(y, span.VoxelType))
                        throw new InvalidDataException("Occupied vertical span capture returned overlapping spans.");
                }
            }

            if (actual.Count != expected.Count || expected.Any(pair =>
                    !actual.TryGetValue(pair.Key, out ushort actualType) || actualType != pair.Value))
                throw new InvalidDataException("Occupied vertical span capture differs from the reference voxel model.");
        }
    }

    private static void VerifySpanEnumeration(
        RleVoxelStorage storage,
        Dictionary<(int X, int Y, int Z), ushort> reference)
    {
        var remaining = new Dictionary<(int X, int Y, int Z), ushort>(reference);
        int expandedCount = 0;
        int spanCount = 0;
        foreach (RleVoxelSpan span in storage.EnumerateSpans())
        {
            spanCount++;
            if (span.VoxelType == 0 || span.Length <= 0)
                throw new InvalidDataException("RLE span enumeration returned an empty or invalid span.");

            for (int y = span.StartY; y < checked(span.StartY + span.Length); y++)
            {
                var key = (span.X, y, span.Z);
                if (!remaining.TryGetValue(key, out ushort expectedType) || expectedType != span.VoxelType)
                    throw new InvalidDataException("RLE span enumeration returned a missing, duplicate, or incorrect voxel.");
                remaining.Remove(key);
                expandedCount++;
            }
        }

        if (remaining.Count != 0 || expandedCount != reference.Count)
            throw new InvalidDataException("RLE span enumeration did not cover every stored voxel exactly once.");
        if (spanCount > expandedCount)
            throw new InvalidDataException("RLE span enumeration produced more spans than stored voxels.");
    }

    private static void VerifyHeightsAndTransitions(
        RleVoxelStorage storage,
        Dictionary<(int X, int Y, int Z), ushort> reference,
        Random random,
        CancellationToken cancellationToken)
    {
        for (int sample = 0; sample < 32; sample++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int x = random.Next(-42, 43);
            int z = random.Next(-42, 43);
            int limit = random.Next(1, 1_001);
            int expectedHeight = -1;
            for (int y = limit - 1; y >= 0; y--)
            {
                if (GetExpected(reference, x, y, z) == 0) continue;
                expectedHeight = y;
                break;
            }

            if (storage.GetSurfaceHeight(x, z, limit) != expectedHeight)
                throw new InvalidDataException("Surface-height query differs from the reference model.");

            int minY = random.Next(0, 701);
            int maxY = minY + random.Next(1, 301);
            var expectedTransitions = new List<RleSurfaceTransition>();
            ushort previous = minY > 0 ? GetExpected(reference, x, minY - 1, z) : (ushort)0;
            for (int y = minY; y < maxY; y++)
            {
                ushort current = GetExpected(reference, x, y, z);
                if (current != previous)
                    expectedTransitions.Add(new RleSurfaceTransition(y, previous, current));
                previous = current;
            }

            IReadOnlyList<RleSurfaceTransition> actual = storage.GetColumnTransitions(x, z, minY, maxY);
            if (actual.Count != expectedTransitions.Count)
                throw new InvalidDataException("Column transition count differs from the reference model.");
            for (int index = 0; index < actual.Count; index++)
            {
                if (actual[index] != expectedTransitions[index])
                    throw new InvalidDataException("Column transition data differs from the reference model.");
            }
        }

        if (storage.GetSurfaceHeight(0, 0, 0) != -1 ||
            storage.GetColumnTransitions(0, 0, 10, 10).Count != 0)
            throw new InvalidDataException("Empty height or transition range returned data.");
    }

    private static ushort GetExpected(
        Dictionary<(int X, int Y, int Z), ushort> reference, int x, int y, int z) =>
        reference.TryGetValue((x, y, z), out ushort type) ? type : (ushort)0;

    private static void SetExpected(
        Dictionary<(int X, int Y, int Z), ushort> reference, int x, int y, int z, ushort type)
    {
        var key = (x, y, z);
        if (type == 0) reference.Remove(key);
        else reference[key] = type;
    }

    private static RleStorageDiagnosticResult MeasureSparseRegionColumnEnumeration(CancellationToken cancellationToken)
    {
        const int occupiedColumns = 2_000;
        const int minCoordinate = -100_000;
        const int maxCoordinate = 100_000;
        const int iterations = 3;
        var storage = new RleVoxelStorage();
        for (int index = 0; index < occupiedColumns; index++)
        {
            if ((index & 127) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int x = -50_000 + index * 50;
            int z = 40_000 - index * 37;
            storage.SetVoxelType(x, 64, z, 1);
        }

        long ticks = 0;
        long allocated = 0;
        for (int iteration = 0; iteration <= iterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int found = 0;
            long allocationStart = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            foreach (RleVoxelColumnAddress _ in storage.EnumerateOccupiedColumnsInRegion(
                minCoordinate, maxCoordinate, 0, 128, minCoordinate, maxCoordinate))
                found++;
            long elapsed = Stopwatch.GetTimestamp() - start;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
            if (found != occupiedColumns)
                throw new InvalidDataException("Sparse region query omitted or duplicated occupied columns.");
            if (iteration > 0)
            {
                ticks += elapsed;
                allocated += bytes;
            }
        }

        return new RleStorageDiagnosticResult(
            "Sparse clear query: 2,000 occupied columns in a 200,001 × 200,001 selection",
            ticks * 1_000.0 / Stopwatch.Frequency / iterations,
            allocated / iterations, occupiedColumns, "occupied columns", iterations);
    }

    private static RleStorageDiagnosticResult MeasureSparseVerticalSpanEnumeration(CancellationToken cancellationToken)
    {
        const int occupiedColumns = 2_000;
        const int iterations = 3;
        var storage = new RleVoxelStorage();
        for (int index = 0; index < occupiedColumns; index++)
        {
            if ((index & 127) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int x = -50_000 + index * 50;
            int z = 40_000 - index * 37;
            storage.SetVoxelType(x, 64, z, 1);
            storage.SetVoxelType(x, 2_048, z, 1);
            storage.SetVoxelType(x, 4_090, z, 1);
        }

        long ticks = 0;
        long allocated = 0;
        const int expectedSpans = occupiedColumns * 3;
        for (int iteration = 0; iteration <= iterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int found = 0;
            long allocationStart = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            foreach (RleVoxelSpan _ in storage.EnumerateOccupiedSpansInRegion(
                -100_000, 100_000, 0, 4_096, -100_000, 100_000))
                found++;
            long elapsed = Stopwatch.GetTimestamp() - start;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
            if (found != expectedSpans)
                throw new InvalidDataException("Sparse vertical-span query omitted or duplicated an occupied run.");
            if (iteration > 0)
            {
                ticks += elapsed;
                allocated += bytes;
            }
        }

        return new RleStorageDiagnosticResult(
            "Sparse vertical spans: 6,000 runs across 2,000 columns in a 4,096-block-high selection",
            ticks * 1_000.0 / Stopwatch.Frequency / iterations,
            allocated / iterations, expectedSpans, "occupied spans", iterations);
    }

    private static RleStorageDiagnosticResult MeasureRleVerticalFill(CancellationToken cancellationToken)
    {
        const int width = 16;
        const int depth = 16;
        const int height = 300;
        const int iterations = 3;
        long ticks = 0;
        long allocated = 0;
        int runs = 0;

        for (int iteration = 0; iteration <= iterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long allocationStart = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var storage = new RleVoxelStorage();
            for (int z = 0; z < depth; z++)
            for (int x = 0; x < width; x++)
                storage.SetVoxelSpan(x, z, 0, height, 1);
            long elapsed = Stopwatch.GetTimestamp() - start;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
            if (storage.StoredVoxelCount != width * depth * height)
                throw new InvalidDataException("RLE vertical-fill benchmark returned an incorrect voxel count.");
            if (!storage.Validate(out string error))
                throw new InvalidDataException("RLE vertical-fill benchmark failed validation: " + error);
            if (iteration > 0)
            {
                ticks += elapsed;
                allocated += bytes;
                runs = checked((int)storage.StoredRunCount);
            }
        }

        return new RleStorageDiagnosticResult(
            "RLE vertical fill: 256 columns × 300 blocks",
            ticks * 1_000.0 / Stopwatch.Frequency / iterations,
            allocated / iterations, runs, "runs", iterations);
    }

    private static RleStorageDiagnosticResult MeasureDictionaryVerticalFill(CancellationToken cancellationToken)
    {
        const int width = 16;
        const int depth = 16;
        const int height = 300;
        const int iterations = 3;
        const int blockCount = width * depth * height;
        long ticks = 0;
        long allocated = 0;
        int finalCount = 0;

        for (int iteration = 0; iteration <= iterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long allocationStart = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var dictionary = new Dictionary<(int X, int Y, int Z), ushort>(blockCount);
            for (int z = 0; z < depth; z++)
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
                dictionary[(x, y, z)] = 1;
            long elapsed = Stopwatch.GetTimestamp() - start;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
            if (dictionary.Count != blockCount)
                throw new InvalidDataException("Dictionary vertical-fill benchmark returned an incorrect block count.");
            if (iteration > 0)
            {
                ticks += elapsed;
                allocated += bytes;
                finalCount = dictionary.Count;
            }
        }

        return new RleStorageDiagnosticResult(
            "Dictionary vertical fill baseline: 256 columns × 300 blocks",
            ticks * 1_000.0 / Stopwatch.Frequency / iterations,
            allocated / iterations, finalCount, "blocks", iterations);
    }
}
