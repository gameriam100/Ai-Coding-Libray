namespace VoxelForge.Native;

internal static class ChunkRangeMathDiagnostics
{
    public static void RunAll()
    {
        Require(
            ChunkRangeMath.GetAffectedChunkBounds(
                new Cell(1, 1, 1), new Cell(14, 14, 14), 16),
            new ChunkKeyBounds(0, 0, 0, 0, 0, 0),
            "An interior selection unexpectedly expanded beyond its render chunk.");

        Require(
            ChunkRangeMath.GetAffectedChunkBounds(
                new Cell(0, 0, 0), new Cell(15, 15, 15), 16),
            new ChunkKeyBounds(-1, -1, -1, 1, 1, 1),
            "A selection covering one complete chunk missed its face/edge/corner neighbors.");

        Require(
            ChunkRangeMath.GetAffectedChunkBounds(
                new Cell(15, 2, 2), new Cell(16, 13, 13), 16),
            new ChunkKeyBounds(0, 0, 0, 1, 0, 0),
            "A selection crossing an internal chunk seam expanded outside its touched chunks.");

        Require(
            ChunkRangeMath.GetAffectedChunkBounds(
                new Cell(-16, -16, -16), new Cell(-1, -1, -1), 16),
            new ChunkKeyBounds(-2, -2, -2, 0, 0, 0),
            "Negative-coordinate selection bounds used truncating division instead of floor division.");

        Require(
            ChunkRangeMath.GetAffectedChunkBounds(
                new Cell(1, 1, 1), new Cell(14, 14, 14), 16, chunkPadding: 1),
            new ChunkKeyBounds(-1, -1, -1, 1, 1, 1),
            "Explicit chunk padding was not applied around the selection.");

        bool rejectedInvalidRange = false;
        try
        {
            ChunkRangeMath.GetAffectedChunkBounds(
                new Cell(2, 0, 0), new Cell(1, 0, 0), 16);
        }
        catch (ArgumentException)
        {
            rejectedInvalidRange = true;
        }
        if (!rejectedInvalidRange)
            throw new InvalidOperationException("Chunk range calculation accepted inverted selection bounds.");

        Console.WriteLine("PASS: selection chunk bounds, boundary neighbors, signed coordinates, and chunk padding.");
    }

    private static void Require(
        ChunkKeyBounds actual, ChunkKeyBounds expected, string message)
    {
        if (actual != expected)
            throw new InvalidOperationException(
                $"{message} Expected {expected}; received {actual}.");
    }
}
