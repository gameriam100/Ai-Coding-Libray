using System;
using System.Globalization;

namespace VoxelForge.Native;

/// <summary>
/// Orientation of a hidden block variant: quarter turns clockwise seen from above,
/// optionally mirrored vertically. Turning and mirroring commute.
/// Variant ids are "&lt;base&gt;@r1", "@r2f", "@f".
/// Cube arrays are indexed x + 16 * (z + 16 * y); texture tiles are 16x16 with row 0 at
/// the top of the image, which the mesher maps to +Z (top/bottom faces) and +Y (sides).
/// </summary>
internal readonly record struct BlockOrientation
{
    public const int Size = 16;

    public BlockOrientation(int rotation, bool flipped)
    {
        Rotation = ((rotation % 4) + 4) % 4;
        Flipped = flipped;
    }

    public int Rotation { get; }
    public bool Flipped { get; }
    public bool IsIdentity => Rotation == 0 && !Flipped;

    public BlockOrientation Rotate(int quarterTurns = 1) => new(Rotation + quarterTurns, Flipped);
    public BlockOrientation Flip() => new(Rotation, !Flipped);

    public string Suffix => IsIdentity ? "" :
        "@" + (Rotation == 0 ? "" : "r" + Rotation.ToString(CultureInfo.InvariantCulture)) + (Flipped ? "f" : "");

    public string Compose(string baseId) => baseId + Suffix;

    /// <summary>Splits a variant id. Anything without a valid suffix is its own base.</summary>
    public static bool TryParse(string id, out string baseId, out BlockOrientation orientation)
    {
        baseId = id;
        orientation = default;
        int at = id.LastIndexOf('@');
        if (at <= 0) return false;
        ReadOnlySpan<char> suffix = id.AsSpan(at + 1);
        int rotation = 0;
        if (suffix.Length >= 2 && suffix[0] == 'r' && suffix[1] is >= '1' and <= '3')
        {
            rotation = suffix[1] - '0';
            suffix = suffix[2..];
        }
        bool flipped = suffix.Length == 1 && suffix[0] == 'f';
        if (flipped) suffix = default;
        if (suffix.Length != 0 || (rotation == 0 && !flipped)) return false;
        baseId = id[..at];
        orientation = new BlockOrientation(rotation, flipped);
        return true;
    }

    /// <summary>Returns a new oriented copy of a 16x16x16 array (shape bits or per-voxel materials).</summary>
    public T[] Apply<T>(T[] cube)
    {
        ArgumentNullException.ThrowIfNull(cube);
        if (cube.Length != Size * Size * Size) throw new ArgumentException("Expected 4096 cells.", nameof(cube));
        var result = new T[cube.Length];
        for (int y = 0; y < Size; y++)
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            int tx = x, ty = Flipped ? Size - 1 - y : y, tz = z;
            for (int turn = 0; turn < Rotation; turn++)
                (tx, tz) = (Size - 1 - tz, tx);
            result[tx + Size * (tz + Size * ty)] = cube[x + Size * (z + Size * y)];
        }
        return result;
    }

    /// <summary>Orients the three BGRA face tiles (16x16, 4 bytes per texel).</summary>
    public (byte[] Top, byte[] Side, byte[] Bottom) ApplyTiles(byte[] top, byte[] side, byte[] bottom)
    {
        byte[] newTop = RotateTile(Flipped ? bottom : top);
        byte[] newBottom = RotateTile(Flipped ? top : bottom);
        byte[] newSide = Flipped ? MirrorRows(side) : (byte[])side.Clone();
        return (newTop, newSide, newBottom);
    }

    private byte[] RotateTile(byte[] tile)
    {
        byte[] current = (byte[])tile.Clone();
        for (int turn = 0; turn < Rotation; turn++)
        {
            var next = new byte[current.Length];
            for (int row = 0; row < Size; row++)
            for (int column = 0; column < Size; column++)
                Buffer.BlockCopy(current, (column * Size + (Size - 1 - row)) * 4, next, (row * Size + column) * 4, 4);
            current = next;
        }
        return current;
    }

    private static byte[] MirrorRows(byte[] tile)
    {
        var result = new byte[tile.Length];
        for (int row = 0; row < Size; row++)
            Buffer.BlockCopy(tile, (Size - 1 - row) * Size * 4, result, row * Size * 4, Size * 4);
        return result;
    }
}

/// <summary>Rules for block ids that can be rebuilt from the id itself.</summary>
internal static class BlockIds
{
    public const string ColorPrefix = "custom_color_";
    public const string SolidColorSource = "solid";

    public static string Color(string sourceId, byte r, byte g, byte b) =>
        $"{ColorPrefix}{sourceId}_{r:X2}{g:X2}{b:X2}";

    public static bool TryParseColor(string id, out string sourceId, out byte r, out byte g, out byte b)
    {
        sourceId = "";
        r = g = b = 0;
        int split = id.LastIndexOf('_');
        if (!id.StartsWith(ColorPrefix, StringComparison.OrdinalIgnoreCase) ||
            split <= ColorPrefix.Length || id.Length - split - 1 != 6 ||
            !int.TryParse(id.AsSpan(split + 1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
            return false;
        sourceId = id[ColorPrefix.Length..split];
        r = (byte)(rgb >> 16);
        g = (byte)(rgb >> 8);
        b = (byte)rgb;
        return true;
    }

    /// <summary>True when the id is known, or is a variant or colour of something known.</summary>
    public static bool CanResolve(string id, Func<string, bool> isKnown)
    {
        if (isKnown(id)) return true;
        if (BlockOrientation.TryParse(id, out string baseId, out _)) return CanResolve(baseId, isKnown);
        return TryParseColor(id, out string source, out _, out _, out _) &&
            (source == SolidColorSource || isKnown(source));
    }
}
