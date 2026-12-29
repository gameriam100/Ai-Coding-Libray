namespace VoxelForge.Native;

internal readonly record struct ChunkSubmissionRange(int FirstChunkIndex, int ChunkCount);

internal static class ChunkSubmissionBatchPolicy
{
    public static void FillUnbatched(int residentChunkCount, List<ChunkSubmissionRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (residentChunkCount < 0)
            throw new ArgumentOutOfRangeException(nameof(residentChunkCount));

        ranges.Clear();
        for (int i = 0; i < residentChunkCount; i++)
            ranges.Add(new ChunkSubmissionRange(i, 1));
    }
}
