using System.Diagnostics;
using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

/// <summary>What a measured frame was drawn with; results arrive after later frames started.</summary>
internal readonly record struct FrameTag(
    FrameKind Kind, float Scale, float StaticScale, float Floor, bool AtFloor,
    int DistanceStep, bool CanShrink, int LimitPercent, int FrameRateLimit, double CpuMilliseconds);

internal readonly record struct FrameSample(double GpuMilliseconds, FrameTag Tag);

/// <summary>
/// GPU time of whole frames, uploads included, from two GL timestamps around them
/// (they do not clash with the renderer's own elapsed-time queries). A fence lets
/// the caller wait for the frame; without usable timestamps the wall time until the
/// fence passed stands in. Used only on the thread that owns the context.
/// </summary>
internal sealed class GpuFrameMeter : IDisposable
{
    private const int Slots = 8;
    private readonly int[] _queries = new int[Slots * 2];
    private readonly FrameTag[] _tags = new FrameTag[Slots];
    private readonly bool _timestamps;
    private int _first;
    private int _pending;
    private long _began;
    // Wall time of the newest frame once it was waited for, else 0.
    private double _wallMilliseconds;

    public GpuFrameMeter()
    {
        GL.GetQuery(QueryTarget.Timestamp, GetQueryParam.QueryCounterBits, out int bits);
        _timestamps = bits > 0;
        if (_timestamps) GL.GenQueries(_queries.Length, _queries);
    }

    public void Begin()
    {
        _began = Stopwatch.GetTimestamp();
        _wallMilliseconds = 0;
        if (_pending == Slots || (!_timestamps && _pending > 0)) Drop();
        if (_timestamps) GL.QueryCounter(_queries[(_first + _pending) % Slots * 2], QueryCounterTarget.Timestamp);
    }

    public void End(in FrameTag tag)
    {
        int slot = (_first + _pending) % Slots;
        if (_timestamps) GL.QueryCounter(_queries[slot * 2 + 1], QueryCounterTarget.Timestamp);
        _tags[slot] = tag;
        _pending++;
    }

    /// <summary>
    /// Blocks until the GPU has finished everything submitted and returns the wall time
    /// since <see cref="Begin"/>. <paramref name="pause"/> sleeps about a millisecond.
    /// After giving up the frame stays unfinished: <see cref="TryTake"/> only polls it.
    /// </summary>
    public double WaitForFrame(Func<bool> abort, Action pause)
    {
        IntPtr fence = GL.FenceSync(SyncCondition.SyncGpuCommandsComplete, WaitSyncFlags.None);
        var flags = ClientWaitSyncFlags.SyncFlushCommandsBit;
        // A driver that never signals must not hang the render thread.
        bool passed = FenceWait.Until(() =>
        {
            WaitSyncStatus status = GL.ClientWaitSync(fence, flags, 0);
            flags = ClientWaitSyncFlags.None;
            return status == WaitSyncStatus.TimeoutExpired ? null : status != WaitSyncStatus.WaitFailed;
        }, () => abort() || Stopwatch.GetElapsedTime(_began).TotalSeconds >= 2, pause);
        GL.DeleteSync(fence);
        double milliseconds = Stopwatch.GetElapsedTime(_began).TotalMilliseconds;
        if (passed) _wallMilliseconds = milliseconds;
        return milliseconds;
    }

    /// <summary>The oldest finished frame, if any.</summary>
    public bool TryTake(out FrameSample sample)
    {
        sample = default;
        if (_pending == 0) return false;
        double milliseconds;
        if (_timestamps)
        {
            int end = _queries[_first * 2 + 1];
            // After a wait every result is read (blocking if need be): some drivers report
            // them as available only later, and the frame's cost is needed now.
            if (_wallMilliseconds <= 0)
            {
                GL.GetQueryObject(end, GetQueryObjectParam.QueryResultAvailable, out int available);
                if (available == 0) return false;
            }
            GL.GetQueryObject(_queries[_first * 2], GetQueryObjectParam.QueryResult, out long from);
            GL.GetQueryObject(end, GetQueryObjectParam.QueryResult, out long to);
            milliseconds = (to - from) / 1_000_000.0;
            // The GPU cannot have worked on a frame longer than it took to get it back.
            if (_pending == 1 && _wallMilliseconds > 0)
                milliseconds = milliseconds > 0 ? Math.Min(milliseconds, _wallMilliseconds) : _wallMilliseconds;
        }
        else
        {
            if (_wallMilliseconds <= 0) return false;
            milliseconds = _wallMilliseconds;
        }
        sample = new FrameSample(Math.Max(0, milliseconds), _tags[_first]);
        Drop();
        return true;
    }

    private void Drop()
    {
        _first = (_first + 1) % Slots;
        _pending--;
    }

    public void Dispose()
    {
        if (_timestamps) GL.DeleteQueries(_queries.Length, _queries);
    }
}
