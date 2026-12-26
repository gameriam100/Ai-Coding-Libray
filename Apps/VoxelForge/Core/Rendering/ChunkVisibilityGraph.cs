using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>
/// Cave culling. Each chunk stores which of its 15 face pairs connect through non-opaque
/// cells; a BFS from the camera chunk marks what can be seen. Faces: 0 -X, 1 +X, 2 -Y,
/// 3 +Y, 4 -Z, 5 +Z. Unknown chunks count as fully open. Not thread-safe.
/// </summary>
internal sealed class ChunkVisibilityGraph
{
    public const ushort AllConnected = 0x7FFF;
    private const int ChunkCells = 16 * 16 * 16;

    private readonly Dictionary<(int X, int Y, int Z), ushort> _chunks = new();
    private bool[] _visible = Array.Empty<bool>();
    private byte[] _entered = Array.Empty<byte>();
    private readonly Queue<(int X, int Y, int Z, int Face)> _queue = new();
    private (bool Enabled, (int, int, int) Camera, (int, int, int) Min, (int, int, int) Max, long Revision) _computed;
    private bool _hasResult;
    private (int X, int Y, int Z) _min, _size;
    private bool _enabled;

    /// <summary>Changes whenever stored connectivity changes.</summary>
    public long Revision { get; private set; }

    public static int PairBit(int a, int b)
    {
        if (a == b || (uint)a > 5 || (uint)b > 5) throw new ArgumentOutOfRangeException(nameof(a));
        if (a > b) (a, b) = (b, a);
        return a * (11 - a) / 2 + b - a - 1;
    }

    public static bool Connects(ushort connectivity, int a, int b) =>
        a != b && (connectivity >> PairBit(a, b) & 1) != 0;

    /// <summary>Flood fill of the non-opaque cells; <paramref name="opaque"/> is x + 16*(y + 16*z).</summary>
    public static ushort ComputeConnectivity(ReadOnlySpan<bool> opaque)
    {
        if (opaque.Length != ChunkCells) throw new ArgumentException("A chunk has 4096 cells.", nameof(opaque));
        int solid = 0;
        foreach (bool cell in opaque)
            if (cell) solid++;
        // Fewer than 16x16 opaque cells cannot separate two faces.
        if (solid < 256) return AllConnected;
        if (solid == ChunkCells) return 0;

        Span<bool> seen = stackalloc bool[ChunkCells];
        opaque.CopyTo(seen);
        Span<int> stack = stackalloc int[ChunkCells];
        int result = 0;
        for (int start = 0; start < ChunkCells; start++)
        {
            if (seen[start] || FacesOf(start) == 0) continue;
            seen[start] = true;
            stack[0] = start;
            int count = 1, faces = 0;
            while (count > 0)
            {
                int cell = stack[--count];
                faces |= FacesOf(cell);
                int x = cell & 15, y = (cell >> 4) & 15, z = cell >> 8;
                if (x > 0) Visit(seen, stack, ref count, cell - 1);
                if (x < 15) Visit(seen, stack, ref count, cell + 1);
                if (y > 0) Visit(seen, stack, ref count, cell - 16);
                if (y < 15) Visit(seen, stack, ref count, cell + 16);
                if (z > 0) Visit(seen, stack, ref count, cell - 256);
                if (z < 15) Visit(seen, stack, ref count, cell + 256);
            }
            for (int a = 0; a < 5; a++)
                for (int b = a + 1; b < 6; b++)
                    if ((faces >> a & faces >> b & 1) != 0) result |= 1 << PairBit(a, b);
        }
        return (ushort)result;

        static void Visit(Span<bool> seen, Span<int> stack, ref int count, int cell)
        {
            if (seen[cell]) return;
            seen[cell] = true;
            stack[count++] = cell;
        }

        static int FacesOf(int cell)
        {
            int x = cell & 15, y = (cell >> 4) & 15, z = cell >> 8;
            return (x == 0 ? 1 : 0) | (x == 15 ? 2 : 0) | (y == 0 ? 4 : 0) |
                   (y == 15 ? 8 : 0) | (z == 0 ? 16 : 0) | (z == 15 ? 32 : 0);
        }
    }

    public void Set((int X, int Y, int Z) chunk, ushort connectivity)
    {
        if (Get(chunk) == connectivity) return;
        _chunks[chunk] = connectivity;
        Revision++;
    }

    public void Remove((int X, int Y, int Z) chunk)
    {
        if (_chunks.Remove(chunk, out ushort old) && old != AllConnected) Revision++;
    }

    public void Clear()
    {
        _chunks.Clear();
        Revision++;
    }

    /// <summary>Inclusive chunk box around every stored chunk; chunks outside it are open.</summary>
    public bool TryGetBounds(out (int X, int Y, int Z) min, out (int X, int Y, int Z) max)
    {
        min = (int.MaxValue, int.MaxValue, int.MaxValue);
        max = (int.MinValue, int.MinValue, int.MinValue);
        foreach (var (x, y, z) in _chunks.Keys)
        {
            min = (Math.Min(min.X, x), Math.Min(min.Y, y), Math.Min(min.Z, z));
            max = (Math.Max(max.X, x), Math.Max(max.Y, y), Math.Max(max.Z, z));
        }
        return _chunks.Count > 0;
    }

    public ushort Get((int X, int Y, int Z) chunk) => _chunks.GetValueOrDefault(chunk, AllConnected);

    /// <summary>
    /// Recomputes visibility inside the inclusive chunk box, only if the inputs or the
    /// graph changed (returns whether it did). Pass enabled = false for orthographic views.
    /// </summary>
    public bool Update((int X, int Y, int Z) camera, (int X, int Y, int Z) min,
        (int X, int Y, int Z) max, bool enabled = true)
    {
        var inputs = (enabled, camera, min, max, Revision);
        if (_hasResult && inputs == _computed) return false;
        _computed = inputs;
        _hasResult = true;
        _enabled = enabled;
        if (!enabled) return true;

        _min = min;
        _size = (checked(max.X - min.X + 1), checked(max.Y - min.Y + 1), checked(max.Z - min.Z + 1));
        if (_size.X <= 0 || _size.Y <= 0 || _size.Z <= 0) throw new ArgumentException("Empty chunk box.", nameof(max));
        int count = checked(_size.X * _size.Y * _size.Z);
        if (_visible.Length < count)
        {
            _visible = new bool[count];
            _entered = new byte[count];
        }
        Array.Clear(_visible);
        Array.Clear(_entered);
        _queue.Clear();

        if (Index(camera.X, camera.Y, camera.Z) >= 0)
            Enter(camera.X, camera.Y, camera.Z, 6); // 6: started here, every face is an exit
        else
        {
            // Outside the box: seed each boundary plane that faces the camera.
            if (camera.X < min.X) Seed(0, min.X, 0, min, max);
            if (camera.X > max.X) Seed(0, max.X, 1, min, max);
            if (camera.Y < min.Y) Seed(1, min.Y, 2, min, max);
            if (camera.Y > max.Y) Seed(1, max.Y, 3, min, max);
            if (camera.Z < min.Z) Seed(2, min.Z, 4, min, max);
            if (camera.Z > max.Z) Seed(2, max.Z, 5, min, max);
        }

        while (_queue.TryDequeue(out var node))
        {
            ushort connectivity = Get((node.X, node.Y, node.Z));
            for (int exit = 0; exit < 6; exit++)
            {
                if (node.Face != 6 && !Connects(connectivity, node.Face, exit)) continue;
                int axis = exit >> 1, sign = (exit & 1) == 0 ? -1 : 1;
                int here = axis == 0 ? node.X : axis == 1 ? node.Y : node.Z;
                int eye = axis == 0 ? camera.X : axis == 1 ? camera.Y : camera.Z;
                if (sign > 0 ? here < eye : here > eye) continue; // only away from the camera
                Enter(node.X + (axis == 0 ? sign : 0), node.Y + (axis == 1 ? sign : 0),
                    node.Z + (axis == 2 ? sign : 0), exit ^ 1);
            }
        }
        return true;
    }

    /// <summary>True when disabled, never computed, or outside the computed box.</summary>
    public bool IsVisible(int x, int y, int z)
    {
        if (!_hasResult || !_enabled) return true;
        int index = Index(x, y, z);
        return index < 0 || _visible[index];
    }

    private void Seed(int axis, int plane, int face, (int X, int Y, int Z) min, (int X, int Y, int Z) max)
    {
        for (int x = axis == 0 ? plane : min.X; x <= (axis == 0 ? plane : max.X); x++)
            for (int y = axis == 1 ? plane : min.Y; y <= (axis == 1 ? plane : max.Y); y++)
                for (int z = axis == 2 ? plane : min.Z; z <= (axis == 2 ? plane : max.Z); z++)
                    Enter(x, y, z, face);
    }

    private void Enter(int x, int y, int z, int face)
    {
        int index = Index(x, y, z);
        if (index < 0) return;
        _visible[index] = true;
        int bit = 1 << face;
        if ((_entered[index] & bit) != 0) return;
        _entered[index] |= (byte)bit;
        _queue.Enqueue((x, y, z, face));
    }

    private int Index(int x, int y, int z)
    {
        long dx = (long)x - _min.X, dy = (long)y - _min.Y, dz = (long)z - _min.Z;
        if ((ulong)dx >= (ulong)_size.X || (ulong)dy >= (ulong)_size.Y || (ulong)dz >= (ulong)_size.Z) return -1;
        return (int)(dx + _size.X * (dy + _size.Y * dz));
    }
}
