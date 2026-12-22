namespace VoxelForge.Native;

internal static class CustomShapeCollisionMapDiagnostics
{
    public static void RunAll()
    {
        var map = new CustomShapeCollisionMap();
        var cell = new Cell(-17, 4, 23);
        var original = new bool[16 * 16 * 16];
        original[123] = true;
        map.Set(cell, original);
        original[123] = false;

        if (!map.TryGetValue(cell, out ReadOnlyMemory<ulong> firstSnapshot) ||
            firstSnapshot.Length != 64 || (firstSnapshot.Span[123 >> 6] & (1UL << (123 & 63))) == 0)
            throw new InvalidOperationException("Custom collision map did not retain an immutable copy of the shape.");

        var replacement = new bool[16 * 16 * 16];
        replacement[456] = true;
        map.Set(cell, replacement);
        replacement[456] = false;
        if (!map.TryGetValue(cell, out ReadOnlyMemory<ulong> secondSnapshot) ||
            secondSnapshot.Length != 64 || (secondSnapshot.Span[456 >> 6] & (1UL << (456 & 63))) == 0 || (secondSnapshot.Span[123 >> 6] & (1UL << (123 & 63))) != 0)
            throw new InvalidOperationException("Custom collision map did not atomically replace a shape snapshot.");

        bool rejectedInvalidShape = false;
        try { map.Set(cell, new bool[15]); }
        catch (ArgumentException) { rejectedInvalidShape = true; }
        if (!rejectedInvalidShape)
            throw new InvalidOperationException("Custom collision map accepted a malformed shape.");

        Parallel.For(0, 64, index =>
        {
            var concurrentShape = new bool[16 * 16 * 16];
            concurrentShape[index] = true;
            map.Set(cell, concurrentShape);
            if (!map.TryGetValue(cell, out ReadOnlyMemory<ulong> snapshot) || snapshot.Length != 64)
                throw new InvalidOperationException("Concurrent custom collision snapshot read failed.");
        });

        if (!map.Remove(cell) || map.TryGetValue(cell, out _))
            throw new InvalidOperationException("Custom collision map did not remove a shape snapshot.");
        map.Clear();
        if (map.Count != 0)
            throw new InvalidOperationException("Custom collision map Clear left stale entries.");
    }
}
