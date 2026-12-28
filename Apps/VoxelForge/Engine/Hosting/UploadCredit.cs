namespace VoxelForge.Engine.Hosting;

internal sealed class UploadCredit
{
    private long _bytes;
    private long _limit;

    internal void Refill(long granted, long limit)
    {
        _limit = limit;
        _bytes = Math.Min(limit, _bytes + granted);
    }

    internal bool Fits(long bytes) => bytes <= _limit;

    internal bool CanSpend(long bytes) => bytes <= _bytes;

    internal void Spend(long bytes) => _bytes -= bytes;
}