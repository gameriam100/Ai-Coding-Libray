namespace VoxelForge.Native;

/// <summary>
/// Where streaming looks: camera and predicted position in blocks, and the horizontal
/// view direction (both zero when no side is preferred). Published by the window for the
/// renderer's upload order, with a test for chunks that are only cached.
/// </summary>
internal sealed record StreamingFocus(
    double X, double Y, double Z,
    double AheadX, double AheadY, double AheadZ,
    double ForwardX, double ForwardZ,
    Func<(int X, int Y, int Z), bool>? IsCached = null,
    double DrawnBlocks = 0,
    double ActiveRenderBlocks = 0,
    int ActiveVerticalChunks = 0)
{
    private static StreamingFocus? _current;
    public static StreamingFocus? Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value);
    }
}

/// <summary>
/// How far from the streaming position the last frame drew, in blocks, while a slow machine
/// cuts the view distance; 0 while the whole view is drawn. Written by the render thread.
/// </summary>
internal static class DrawnDistance
{
    private static double _blocks;
    public static double Blocks
    {
        get => Volatile.Read(ref _blocks);
        set => Volatile.Write(ref _blocks, value);
    }
}

internal static class StreamingPolicy
{
    private const int ChunkSize = 16;
    /// <summary>Chunks this close to the camera's chunk are always loaded.</summary>
    public const int NearRadius = 3;
    /// <summary>Memory never draws less than this many chunks.</summary>
    public const int MinimumRadius = 3;
    /// <summary>cos 60 degrees: wider than the view, so a small turn finds chunks loaded.</summary>
    private const double FrontCosine = 0.5;
    private const double TierWeight = 1e12;

    public static bool IsNear(int dx, int dy, int dz) =>
        Math.Abs((long)dy) <= NearRadius && (long)dx * dx + (long)dz * dz <= NearRadius * NearRadius;

    /// <summary>The camera's chunk and those touching it.</summary>
    public static bool IsBeside(int dx, int dy, int dz) =>
        Math.Abs((long)dx) <= 1 && Math.Abs((long)dy) <= 1 && Math.Abs((long)dz) <= 1;

    /// <summary>0 near, 1 in front, 2 the rest.</summary>
    public static int Tier(int chunkX, int chunkY, int chunkZ, StreamingFocus focus)
    {
        if (IsNear(chunkX - Chunk(focus.X), chunkY - Chunk(focus.Y), chunkZ - Chunk(focus.Z))) return 0;
        double dx = chunkX * (double)ChunkSize + 8 - focus.X, dz = chunkZ * (double)ChunkSize + 8 - focus.Z;
        double length = Math.Sqrt(dx * dx + dz * dz);
        bool noSide = focus.ForwardX == 0 && focus.ForwardZ == 0;
        return noSide || dx * focus.ForwardX + dz * focus.ForwardZ >= FrontCosine * length ? 1 : 2;
    }

    /// <summary>A chunk this far beyond the drawn distance is loaded ahead of being drawn again.</summary>
    private const double DrawnMargin = ChunkSize;
    /// <summary>Time between two hidden chunks: they load only when nothing else does.</summary>
    public const int HiddenLoadMilliseconds = 50;

    /// <summary>True while the cut view distance keeps the chunk from being drawn.</summary>
    public static bool IsHidden(int chunkX, int chunkZ, StreamingFocus focus)
    {
        if (focus.DrawnBlocks <= 0) return false;
        double limit = focus.DrawnBlocks + DrawnMargin;
        return Square(chunkX * (double)ChunkSize + 8 - focus.X) +
            Square(chunkZ * (double)ChunkSize + 8 - focus.Z) > limit * limit;
    }

    /// <summary>Lower loads first: nearest ring, then in front, then the rest; by distance inside each.
    /// Chunks the view does not reach just now come after all others.</summary>
    public static double Priority(int chunkX, int chunkY, int chunkZ, StreamingFocus focus)
    {
        double x = chunkX * (double)ChunkSize + 8, y = chunkY * (double)ChunkSize + 8, z = chunkZ * (double)ChunkSize + 8;
        double here = Square(x - focus.X) + Square(y - focus.Y) + Square(z - focus.Z);
        double ahead = Square(x - focus.AheadX) + Square(y - focus.AheadY) + Square(z - focus.AheadZ);
        int tier = Tier(chunkX, chunkY, chunkZ, focus);
        if (tier > 0 && IsHidden(chunkX, chunkZ, focus)) tier += 2;
        return tier * TierWeight + Math.Min(here, ahead);
    }

    public static bool IsWithinActiveRenderDistance(int chunkX, int chunkY, int chunkZ,
        double x, double y, double z, double horizontalRadius, int verticalRadiusChunks = 0)
    {
        if (horizontalRadius <= 0 || verticalRadiusChunks < 0) return false;
        // The renderer uses a circular horizontal range and a separate vertical chunk
        // range. Measure horizontal distance to the nearest point on the chunk AABB so
        // chunks crossing the view boundary are protected even when their centers are out.
        double dx = Math.Max(0, Math.Max(chunkX * (double)ChunkSize - x,
            x - (chunkX + 1d) * ChunkSize));
        double dz = Math.Max(0, Math.Max(chunkZ * (double)ChunkSize - z,
            z - (chunkZ + 1d) * ChunkSize));
        long verticalDelta = Math.Abs((long)chunkY - Chunk(y));
        return dx * dx + dz * dz <= horizontalRadius * horizontalRadius &&
            verticalDelta <= verticalRadiusChunks;
    }

    public static int Chunk(double block) => (int)Math.Floor(block / ChunkSize);

    /// <summary>
    /// With more chunks than this showing nothing (first load, teleport), each first gets its
    /// far data as a draft: the whole view is there at once and sharpens near to far.
    /// </summary>
    public const int DraftBurst = 128;

    /// <summary>Extra blocks, so a chunk has its full data before its region can be drawn from its chunks.</summary>
    public const float FullDetailMargin = 24f;

    /// <summary>
    /// True while the chunk's region is drawn as a far mesh both from the camera and from
    /// where it will be (the camera plus the lead), so far data is all the chunk needs.
    /// </summary>
    /// <param name="switchDistance">Where regions become far meshes; 0 when they never do.</param>
    public static bool IsFarOnly(int chunkX, int chunkY, int chunkZ, double x, double y, double z,
        double leadX, double leadY, double leadZ, float switchDistance)
    {
        if (switchDistance <= 0) return false;
        float limit = switchDistance + RegionLod.Hysteresis + FullDetailMargin;
        int rx = ChunkRegionMath.FloorDivTwo(chunkX), ry = ChunkRegionMath.FloorDivTwo(chunkY),
            rz = ChunkRegionMath.FloorDivTwo(chunkZ);
        return RegionLod.DistanceToRegion((float)x, (float)y, (float)z, rx, ry, rz) > limit &&
            RegionLod.DistanceToRegion((float)(x + leadX), (float)(y + leadY), (float)(z + leadZ), rx, ry, rz) > limit;
    }

    private static double Square(double value) => value * value;
}

/// <summary>Guesses where the camera will be from its recent positions.</summary>
internal sealed class MotionPredictor
{
    private const double MaximumLead = 96;
    private const double TeleportDistance = 48;
    private const double StoppedSeconds = 0.25;
    private double _time = double.NaN, _x, _y, _z, _vx, _vy, _vz;

    public void Sample(double seconds, double x, double y, double z)
    {
        double dt = seconds - _time, dx = x - _x, dy = y - _y, dz = z - _z;
        if (dt < 0.015) return; // NaN (first sample) falls through
        double moved = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (double.IsNaN(dt) || dt > StoppedSeconds || (moved > TeleportDistance && moved / dt > 200))
            _vx = _vy = _vz = 0;
        else
        {
            double blend = Math.Min(1, dt / 0.15);
            _vx += (dx / dt - _vx) * blend;
            _vy += (dy / dt - _vy) * blend;
            _vz += (dz / dt - _vz) * blend;
        }
        (_time, _x, _y, _z) = (seconds, x, y, z);
    }

    /// <summary>The position <paramref name="horizon"/> seconds on; the given one while standing.</summary>
    public (double X, double Y, double Z) Predict(double seconds, double x, double y, double z, double horizon = 1.0)
    {
        if (double.IsNaN(_time) || seconds - _time > StoppedSeconds ||
            Math.Abs(x - _x) + Math.Abs(y - _y) + Math.Abs(z - _z) > TeleportDistance) return (x, y, z);
        double lx = _vx * horizon, ly = _vy * horizon, lz = _vz * horizon;
        double length = Math.Sqrt(lx * lx + ly * ly + lz * lz);
        double scale = length > MaximumLead ? MaximumLead / length : 1;
        return (x + lx * scale, y + ly * scale, z + lz * scale);
    }
}

/// <summary>
/// Decides, for one streaming pass, which chunks may be loaded within a byte budget.
/// <paramref name="ordered"/> is best first. A chunk that does not fit takes the place of
/// worse loaded chunks; near chunks are always taken.
/// </summary>
internal sealed class StreamingAdmission<TKey>(
    IReadOnlyList<TKey> ordered, long used, long budget, long estimate,
    Func<TKey, long> loadedBytes, Func<TKey, bool> isNear, Action<TKey> evict)
{
    private int _worst = ordered.Count - 1;
    public long Used { get; private set; } = used;
    public int Evicted { get; private set; }

    public bool TryAdmit(int index)
    {
        TKey key = ordered[index];
        // A chunk that already holds memory (a rebuild) takes no new room.
        if (loadedBytes(key) > 0) return true;
        bool near = isNear(key);
        while (Used + estimate > budget)
        {
            while (_worst > index && (loadedBytes(ordered[_worst]) <= 0 || isNear(ordered[_worst]))) _worst--;
            if (_worst <= index)
            {
                if (near) break;
                return false;
            }
            TKey victim = ordered[_worst--];
            Used -= loadedBytes(victim);
            Evicted++;
            evict(victim);
        }
        Used += estimate;
        return true;
    }
}

/// <summary>
/// The view distance memory allows. It steps down when a wanted chunk in view does not fit
/// even after dropping worse ones, and steps up when the next ring would fit again.
/// </summary>
internal sealed class StreamingDistance
{
    private const double LowerInterval = 0.4, RaiseInterval = 1.0;
    private double _lastChange = double.NegativeInfinity, _lastRaise = double.NegativeInfinity;
    private double _raiseWait = RaiseInterval;

    /// <summary>int.MaxValue while everything wanted fits.</summary>
    public int Cap { get; private set; } = int.MaxValue;

    public void Reset()
    {
        Cap = int.MaxValue;
        _lastChange = _lastRaise = double.NegativeInfinity;
        _raiseWait = RaiseInterval;
    }

    /// <summary>A ring was taken back soon after it was given, and none has held since.</summary>
    public bool LastRaiseFailed => _raiseWait > RaiseInterval;

    /// <summary>Memory changed: try the next ring soon, however often it failed before.</summary>
    public void ResetWait() => _raiseWait = RaiseInterval;

    /// <param name="requested">The distance the settings ask for, in chunks.</param>
    /// <param name="shortfall">A chunk in view inside the current distance did not fit.</param>
    /// <param name="nextRingBytes">What the next step would add beyond the radius given: one more ring, or at the
    /// requested distance the ring kept beyond the view once there is no cap. Asked only when it matters.</param>
    /// <returns>True when the cap changed.</returns>
    public bool Step(double seconds, int requested, bool shortfall, long used, long budget, Func<int, long> nextRingBytes)
    {
        int current = Math.Min(Cap, requested);
        if (shortfall)
        {
            if (current <= StreamingPolicy.MinimumRadius || seconds - _lastChange < LowerInterval) return false;
            // A ring that had to be taken back soon makes the next try wait longer.
            _raiseWait = seconds - _lastRaise < 5 ? Math.Min(30, _raiseWait * 2) : RaiseInterval;
            Cap = current - 1;
            _lastChange = seconds;
            return true;
        }
        if (Cap == int.MaxValue) return false;
        // The last ring has held: growing is working, so stop holding back.
        if (_lastChange == _lastRaise && seconds - _lastRaise >= 5) _raiseWait = RaiseInterval;
        if (seconds - _lastChange < _raiseWait || used + nextRingBytes(current) > budget - budget / 10) return false;
        // Lifting the cap grows too: without one, chunks are loaded a ring beyond the view.
        Cap = Cap >= requested ? int.MaxValue : Cap + 1;
        _lastChange = _lastRaise = seconds;
        return true;
    }

    /// <summary>
    /// Something else lowered the distance (the graphics memory is full): grow back from there
    /// as from a shortfall, waiting longer when the last try did not hold.
    /// </summary>
    public void Lowered(double seconds, int radius)
    {
        if (seconds - _lastRaise < 5) _raiseWait = Math.Min(30, _raiseWait * 2);
        _lastRaise = double.NegativeInfinity; // one failed try counts once
        Cap = radius;
        _lastChange = seconds;
    }
}
