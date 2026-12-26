using System.Text;

namespace VoxelForge.Native;

[RegressionSuite]
internal static class BlockOrientationDiagnostics
{
    public static void RunAll()
    {
        IdsRoundTrip();
        ShapesTurnClockwiseAndMirror();
        TilesFollowTheShape();
        VariantAndColorIdsSurviveSaveAndLoad();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void IdsRoundTrip()
    {
        for (int rotation = 0; rotation < 4; rotation++)
        foreach (bool flipped in new[] { false, true })
        {
            var orientation = new BlockOrientation(rotation, flipped);
            string id = orientation.Compose("custom_color_plain_color_AABBCC");
            bool variant = BlockOrientation.TryParse(id, out string baseId, out BlockOrientation parsed);
            Check(variant != orientation.IsIdentity && parsed == orientation &&
                baseId == "custom_color_plain_color_AABBCC", $"Variant id did not round-trip: {id}");
        }
        Check(new BlockOrientation(1, false).Compose("a") == "a@r1" &&
              new BlockOrientation(2, true).Compose("a") == "a@r2f" &&
              new BlockOrientation(0, true).Compose("a") == "a@f", "Variant id format changed.");
        foreach (string plain in new[] { "stone", "a@", "a@r0", "a@r4", "a@ff", "a@x", "@r1" })
            Check(!BlockOrientation.TryParse(plain, out string same, out _) && same == plain, $"Parsed invalid id {plain}.");
        Check(new BlockOrientation(3, false).Rotate().IsIdentity && new BlockOrientation(1, true).Flip().Rotate(-1).IsIdentity,
            "Orientation steps do not wrap.");

        Check(BlockIds.Color("plain_color", 0xAA, 0x0B, 0xCC) == "custom_color_plain_color_AA0BCC", "Colour id format changed.");
        Check(BlockIds.TryParseColor("custom_color_plain_color_AA0BCC", out string source, out byte r, out byte g, out byte b) &&
              source == "plain_color" && r == 0xAA && g == 0x0B && b == 0xCC, "Colour id did not parse.");
        Check(!BlockIds.TryParseColor("custom_color_plain_color_12345", out _, out _, out _, out _), "Parsed a short colour.");
    }

    private static int Index(int x, int y, int z) => x + 16 * (z + 16 * y);

    private static void ShapesTurnClockwiseAndMirror()
    {
        var shape = new bool[4096];
        shape[Index(7, 0, 0)] = true; // north edge, bottom
        bool[] east = new BlockOrientation(1, false).Apply(shape);
        Check(east[Index(15, 0, 7)] && east.Count(v => v) == 1, "One turn must move north to east.");
        Check(new BlockOrientation(2, false).Apply(shape)[Index(8, 0, 15)], "Two turns must move north to south.");
        Check(new BlockOrientation(3, false).Apply(shape)[Index(0, 0, 8)], "Three turns must move north to west.");
        Check(new BlockOrientation(0, true).Apply(shape)[Index(7, 15, 0)], "Flip must mirror vertically.");
        Check(new BlockOrientation(1, true).Apply(shape)[Index(15, 15, 7)], "Turn and flip must combine.");

        var materials = new byte[4096];
        for (int i = 0; i < materials.Length; i++) materials[i] = (byte)(i * 31 % 251);
        byte[] turned = materials;
        for (int i = 0; i < 4; i++) turned = new BlockOrientation(1, false).Apply(turned);
        Check(turned.SequenceEqual(materials), "Four turns must restore materials.");
    }

    private static void TilesFollowTheShape()
    {
        // Mark one texel on the top face by world position and follow it like a voxel.
        const int x = 2, z = 5;
        var top = new byte[1024];
        var bottom = new byte[1024];
        var side = new byte[1024];
        Mark(top, x, 15 - z, 10);
        Mark(bottom, x, 15 - z, 20);
        Mark(side, 3, 1, 30);
        for (int rotation = 0; rotation < 4; rotation++)
        foreach (bool flipped in new[] { false, true })
        {
            var orientation = new BlockOrientation(rotation, flipped);
            var shape = new bool[4096];
            shape[Index(x, 0, z)] = true;
            int cell = Array.IndexOf(orientation.Apply(shape), true);
            int column = cell % 16, row = 15 - cell / 16 % 16;
            (byte[] newTop, byte[] newSide, byte[] newBottom) = orientation.ApplyTiles(top, side, bottom);
            Check(Read(newTop, column, row) == (flipped ? 20 : 10) && Read(newBottom, column, row) == (flipped ? 10 : 20),
                $"Face texel did not follow the shape for {orientation}.");
            Check(Read(newSide, 3, flipped ? 14 : 1) == 30, $"Side texture mirrored wrongly for {orientation}.");
        }

        static void Mark(byte[] tile, int column, int row, byte value) => tile[(row * 16 + column) * 4] = value;
        static byte Read(byte[] tile, int column, int row) => tile[(row * 16 + column) * 4];
    }

    private static void VariantAndColorIdsSurviveSaveAndLoad()
    {
        string[] palette =
        [
            "stone@f", "custom_color_plain_color_112233", "custom_color_plain_color_112233@r3",
            "custom_color_solid_FFFFFF", "custom_texture_abc@r2f"
        ];
        var expected = new BinaryProjectArchive(Encoding.UTF8.GetBytes("{}"), palette,
            Enumerable.Range(0, palette.Length).Select(i => new BinaryProjectRun(i, 0, 0, 1, (ushort)i)).ToArray());
        var known = new HashSet<string>(["stone", "plain_color", "custom_texture_abc"], StringComparer.OrdinalIgnoreCase);
        using var stream = new MemoryStream();
        BinaryProjectArchiveCodec.Write(stream, expected);
        stream.Position = 0;
        BinaryProjectArchive actual = BinaryProjectArchiveCodec.Read(stream, 30_000, 256,
            id => BlockIds.CanResolve(id, known.Contains));
        Check(actual.Palette.SequenceEqual(palette) && actual.Runs.SequenceEqual(expected.Runs),
            "Variant and colour ids did not round-trip.");

        foreach (string unknown in new[] { "nope@r1", "custom_color_nope_112233", "stone@r9", "custom_texture_gone" })
            Check(!BlockIds.CanResolve(unknown, known.Contains), $"Accepted unknown id {unknown}.");
    }
}
