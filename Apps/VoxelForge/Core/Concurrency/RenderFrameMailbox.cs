using System.Diagnostics;
using System.Threading;

namespace VoxelForge.Native;

internal sealed record RenderFrameEnvelope(
    RenderFrameSnapshot Snapshot,
    long Sequence,
    long PublishedTimestamp);

/// <summary>
/// Latest-value mailbox for immutable render snapshots. UI code may publish snapshots;
/// only the thread that owns the active graphics context may consume and render them.
/// Intermediate snapshots are intentionally coalesced because the renderer needs the
/// newest camera/viewport state, not a backlog of obsolete frames.
/// </summary>
internal sealed class RenderFrameMailbox
{
    private RenderFrameEnvelope? _latest;
    private long _sequence;

    public long PublishedSequence => Interlocked.Read(ref _sequence);

    public long Publish(in RenderFrameSnapshot snapshot)
    {
        long sequence = Interlocked.Increment(ref _sequence);
        var envelope = new RenderFrameEnvelope(snapshot, sequence, Stopwatch.GetTimestamp());
        Volatile.Write(ref _latest, envelope);
        return sequence;
    }

    public bool TryReadLatest(ref long lastConsumedSequence, out RenderFrameSnapshot snapshot, out long ageMicroseconds)
    {
        RenderFrameEnvelope? envelope = Volatile.Read(ref _latest);
        if (envelope is null || envelope.Sequence <= lastConsumedSequence)
        {
            snapshot = default;
            ageMicroseconds = 0;
            return false;
        }

        lastConsumedSequence = envelope.Sequence;
        snapshot = envelope.Snapshot;
        long elapsedTicks = Math.Max(0, Stopwatch.GetTimestamp() - envelope.PublishedTimestamp);
        ageMicroseconds = (long)(elapsedTicks * 1_000_000.0 / Stopwatch.Frequency);
        return true;
    }
}
