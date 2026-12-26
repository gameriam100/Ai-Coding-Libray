using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoxelForge.Native;

internal enum ClipMirrorAxis { X, Z }

/// <summary>
/// Immutable copy/paste and structure volume: whole blocks plus microvoxels as
/// string block ids ("" is air). Block linear order is y + SizeY * (z + SizeZ * x),
/// the order of the structure file runs. Microvoxel pages are indexed
/// x + 16 * (z + 16 * y). Rotation is clockwise seen from above (+X turns to +Z).
/// The orient delegate is (id, quarterTurns, flipY) and returns the variant id.
/// </summary>
internal sealed class VoxelClip
{
    public const int MaxCells = 6_000_000;
    public const int MaxEdge = 4096;
    private const int Page = 16;
    private const int PageLength = Page * Page * Page;

    private readonly string[] _palette;
    private readonly ushort[] _cells;
    private readonly Dictionary<int, ushort[]> _micro;
    private Dictionary<int, int> _lights;

    private VoxelClip(int sizeX, int sizeY, int sizeZ, string[] palette, ushort[] cells, Dictionary<int, ushort[]> micro)
    {
        SizeX = sizeX; SizeY = sizeY; SizeZ = sizeZ;
        _palette = palette; _cells = cells; _micro = micro;
        _lights = [];
        foreach (ushort value in cells) if (value != 0) BlockCount++;
        foreach (ushort[] page in micro.Values)
            foreach (ushort value in page) if (value != 0) MicroCount++;
    }

    public int SizeX { get; }
    public int SizeY { get; }
    public int SizeZ { get; }
    public int BlockCount { get; }
    public int MicroCount { get; }
    public IReadOnlyList<string> Palette => _palette;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Structure";
    public DateTime SavedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Custom block definitions the palette needs; opaque here, kept in the file.</summary>
    public List<JsonElement>? Definitions { get; set; }

    public static bool FitsLimit(int sizeX, int sizeY, int sizeZ) =>
        sizeX is > 0 and <= MaxEdge && sizeY is > 0 and <= MaxEdge && sizeZ is > 0 and <= MaxEdge &&
        (long)sizeX * sizeY * sizeZ <= MaxCells;

    /// <summary>
    /// Copies the inclusive block box. Microvoxel cells use global microvoxel
    /// coordinates (16 per block). Entries outside the box or with an empty id are ignored.
    /// </summary>
    public static VoxelClip Capture(
        Cell a, Cell b,
        IEnumerable<(Cell Cell, string Id)> blocks,
        IEnumerable<(Cell Cell, string Id)>? microVoxels = null,
        IEnumerable<(Cell Cell, int Range)>? lights = null)
    {
        var min = new Cell(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        long sx = Math.Abs((long)a.X - b.X) + 1, sy = Math.Abs((long)a.Y - b.Y) + 1, sz = Math.Abs((long)a.Z - b.Z) + 1;
        if (sx > MaxEdge || sy > MaxEdge || sz > MaxEdge || !FitsLimit((int)sx, (int)sy, (int)sz))
            throw new ArgumentException($"A clip is limited to {MaxCells:N0} cells and {MaxEdge} per edge.");

        var palette = new PaletteBuilder();
        var cells = new ushort[sx * sy * sz];
        foreach ((Cell cell, string id) in blocks)
        {
            long x = (long)cell.X - min.X, y = (long)cell.Y - min.Y, z = (long)cell.Z - min.Z;
            if (string.IsNullOrEmpty(id) || x < 0 || y < 0 || z < 0 || x >= sx || y >= sy || z >= sz) continue;
            cells[y + sy * (z + sz * x)] = palette.Index(id);
        }

        var micro = new Dictionary<int, ushort[]>();
        int microCount = 0;
        foreach ((Cell cell, string id) in microVoxels ?? [])
        {
            long x = (long)(cell.X >> 4) - min.X, y = (long)(cell.Y >> 4) - min.Y, z = (long)(cell.Z >> 4) - min.Z;
            if (string.IsNullOrEmpty(id) || x < 0 || y < 0 || z < 0 || x >= sx || y >= sy || z >= sz) continue;
            int block = (int)(y + sy * (z + sz * x));
            if (!micro.TryGetValue(block, out ushort[]? page)) micro[block] = page = new ushort[PageLength];
            int index = (cell.X & 15) + Page * ((cell.Z & 15) + Page * (cell.Y & 15));
            if (page[index] == 0 && ++microCount > MaxCells)
                throw new ArgumentException($"A clip is limited to {MaxCells:N0} microvoxels.");
            page[index] = palette.Index(id);
        }

        var clip = new VoxelClip((int)sx, (int)sy, (int)sz, palette.ToArray(), cells, micro);
        foreach ((Cell cell, int range) in lights ?? [])
        {
            long x = (long)cell.X - min.X, y = (long)cell.Y - min.Y, z = (long)cell.Z - min.Z;
            if (x < 0 || y < 0 || z < 0 || x >= sx || y >= sy || z >= sz) continue;
            int index = (int)(y + sy * (z + sz * x));
            if (cells[index] != 0) clip._lights[index] = range;
        }
        return clip;
    }

    /// <summary>Lit blocks and their range, offset like Blocks.</summary>
    public IEnumerable<(Cell Cell, int Range)> Lights(Cell origin = default)
    {
        foreach ((int index, int range) in _lights)
        {
            Cell local = Local(index);
            yield return (new Cell(origin.X + local.X, origin.Y + local.Y, origin.Z + local.Z), range);
        }
    }

    public string Get(int x, int y, int z)
    {
        if ((uint)x >= SizeX || (uint)y >= SizeY || (uint)z >= SizeZ)
            throw new ArgumentOutOfRangeException(nameof(x), "Position is outside the clip.");
        return _palette[_cells[y + SizeY * (z + SizeZ * x)]];
    }

    /// <summary>True when the clip has a block or small blocks at this position; false outside it.</summary>
    public bool HasContent(int x, int y, int z)
    {
        if ((uint)x >= SizeX || (uint)y >= SizeY || (uint)z >= SizeZ) return false;
        int index = y + SizeY * (z + SizeZ * x);
        return _cells[index] != 0 || _micro.ContainsKey(index);
    }

    /// <summary>Occupied blocks, offset by the given minimum corner.</summary>
    public IEnumerable<(Cell Cell, string Id)> Blocks(Cell origin = default)
    {
        for (int index = 0; index < _cells.Length; index++)
        {
            if (_cells[index] == 0) continue;
            Cell local = Local(index);
            yield return (new Cell(origin.X + local.X, origin.Y + local.Y, origin.Z + local.Z), _palette[_cells[index]]);
        }
    }

    /// <summary>Occupied microvoxels in global microvoxel coordinates; origin is in blocks.</summary>
    public IEnumerable<(Cell Cell, string Id)> MicroVoxels(Cell origin = default)
    {
        foreach ((int block, ushort[] page) in _micro)
        {
            Cell local = Local(block);
            int baseX = (origin.X + local.X) * Page, baseY = (origin.Y + local.Y) * Page, baseZ = (origin.Z + local.Z) * Page;
            for (int index = 0; index < PageLength; index++)
                if (page[index] != 0)
                    yield return (new Cell(baseX + (index & 15), baseY + (index >> 8), baseZ + ((index >> 4) & 15)), _palette[page[index]]);
        }
    }

    public VoxelClip RotateY(int quarterTurns, Func<string, int, bool, string> orient)
    {
        ArgumentNullException.ThrowIfNull(orient);
        int turns = quarterTurns & 3;
        if (turns == 0) return this;
        VoxelClip result = this;
        for (int turn = 0; turn < turns; turn++)
        {
            int depth = result.SizeZ;
            result = result.Transform(result.SizeZ, result.SizeX, (x, y, z) => (depth - 1 - z, y, x));
        }
        return result.MapPalette(id => orient(id, turns, false));
    }

    public VoxelClip FlipY(Func<string, int, bool, string> orient)
    {
        ArgumentNullException.ThrowIfNull(orient);
        return Transform(SizeX, SizeZ, (x, y, z) => (x, SizeY - 1 - y, z)).MapPalette(id => orient(id, 0, true));
    }

    /// <summary>
    /// Mirrors positions and microvoxels. A block variant cannot be mirrored directly,
    /// so shapeOf returns its 4096-entry shape (0 empty, otherwise a material key; null
    /// for a cube) and the rotation equal to the mirrored shape is requested from orient.
    /// Ids with no such rotation stay unchanged and are counted in unmatched.
    /// </summary>
    public VoxelClip Mirror(
        ClipMirrorAxis axis,
        Func<string, int, bool, string> orient,
        Func<string, ushort[]?> shapeOf,
        out int unmatched)
    {
        ArgumentNullException.ThrowIfNull(orient);
        ArgumentNullException.ThrowIfNull(shapeOf);
        bool alongX = axis == ClipMirrorAxis.X;
        VoxelClip moved = Transform(SizeX, SizeZ,
            (x, y, z) => alongX ? (SizeX - 1 - x, y, z) : (x, y, SizeZ - 1 - z));
        int failed = 0;
        VoxelClip result = moved.MapPalette(id =>
        {
            ushort[]? shape = shapeOf(id);
            if (shape is null) return id;
            int turns = MatchingTurns(shape, alongX);
            if (turns < 0) { failed++; return id; }
            return turns == 0 ? id : orient(id, turns, false);
        });
        unmatched = failed;
        return result;
    }

    // Quarter turns whose rotation of the shape equals its mirror image, or -1.
    private static int MatchingTurns(ushort[] shape, bool alongX)
    {
        if (shape.Length != PageLength) throw new ArgumentException("A shape has 4096 entries.");
        var mirrored = new ushort[PageLength];
        for (int index = 0; index < PageLength; index++)
        {
            int x = index & 15, z = (index >> 4) & 15, y = index >> 8;
            mirrored[(alongX ? 15 - x : x) + Page * ((alongX ? z : 15 - z) + Page * y)] = shape[index];
        }

        var rotated = new ushort[PageLength];
        for (int turns = 0; turns < 4; turns++)
        {
            for (int index = 0; index < PageLength; index++)
            {
                int x = index & 15, z = (index >> 4) & 15, y = index >> 8;
                for (int turn = 0; turn < turns; turn++) (x, z) = (15 - z, x);
                rotated[x + Page * (z + Page * y)] = shape[index];
            }
            if (rotated.AsSpan().SequenceEqual(mirrored)) return turns;
        }
        return -1;
    }

    // The map sends a source block (or voxel within its page) to its destination.
    private VoxelClip Transform(int newSizeX, int newSizeZ, Func<int, int, int, (int X, int Y, int Z)> map)
    {
        var cells = new ushort[_cells.Length];
        for (int index = 0; index < _cells.Length; index++)
        {
            if (_cells[index] == 0) continue;
            Cell from = Local(index);
            (int x, int y, int z) = map(from.X, from.Y, from.Z);
            cells[y + SizeY * (z + newSizeZ * x)] = _cells[index];
        }

        // The same symmetry inside one page: derive it from where the block axes go.
        (int X, int Y, int Z) zero = map(0, 0, 0), ux = map(1, 0, 0), uy = map(0, 1, 0), uz = map(0, 0, 1);
        var permutation = new int[PageLength];
        for (int index = 0; index < PageLength; index++)
        {
            int x = 2 * (index & 15) - 15, z = 2 * ((index >> 4) & 15) - 15, y = 2 * (index >> 8) - 15;
            int nx = x * (ux.X - zero.X) + y * (uy.X - zero.X) + z * (uz.X - zero.X);
            int ny = x * (ux.Y - zero.Y) + y * (uy.Y - zero.Y) + z * (uz.Y - zero.Y);
            int nz = x * (ux.Z - zero.Z) + y * (uy.Z - zero.Z) + z * (uz.Z - zero.Z);
            permutation[index] = (nx + 15) / 2 + Page * ((nz + 15) / 2 + Page * ((ny + 15) / 2));
        }

        var micro = new Dictionary<int, ushort[]>(_micro.Count);
        foreach ((int block, ushort[] page) in _micro)
        {
            Cell from = Local(block);
            (int x, int y, int z) = map(from.X, from.Y, from.Z);
            var turned = new ushort[PageLength];
            for (int index = 0; index < PageLength; index++) turned[permutation[index]] = page[index];
            micro[y + SizeY * (z + newSizeZ * x)] = turned;
        }

        var lights = new Dictionary<int, int>(_lights.Count);
        foreach ((int index, int range) in _lights)
        {
            Cell from = Local(index);
            (int x, int y, int z) = map(from.X, from.Y, from.Z);
            lights[y + SizeY * (z + newSizeZ * x)] = range;
        }

        return new VoxelClip(newSizeX, SizeY, newSizeZ, _palette, cells, micro)
            { Name = Name, Id = Id, SavedAt = SavedAt, Definitions = Definitions, _lights = lights };
    }

    private VoxelClip MapPalette(Func<string, string> map)
    {
        var palette = new PaletteBuilder();
        var remap = new ushort[_palette.Length];
        for (int index = 1; index < _palette.Length; index++)
        {
            string id = map(_palette[index]);
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException($"No variant id for '{_palette[index]}'.");
            remap[index] = palette.Index(id);
        }

        var cells = new ushort[_cells.Length];
        for (int index = 0; index < cells.Length; index++) cells[index] = remap[_cells[index]];
        var micro = new Dictionary<int, ushort[]>(_micro.Count);
        foreach ((int block, ushort[] page) in _micro)
        {
            var mapped = new ushort[PageLength];
            for (int index = 0; index < PageLength; index++) mapped[index] = remap[page[index]];
            micro[block] = mapped;
        }

        return new VoxelClip(SizeX, SizeY, SizeZ, palette.ToArray(), cells, micro)
            { Name = Name, Id = Id, SavedAt = SavedAt, Definitions = Definitions, _lights = _lights };
    }

    private Cell Local(int index) =>
        new(index / (SizeY * SizeZ), index % SizeY, index / SizeY % SizeZ);

    /// <summary>Version 2 keeps the version 1 field names, so older builds still list and load the blocks.</summary>
    public string ToJson()
    {
        var file = new FileDto
        {
            Version = 2, Id = Id, Name = Name, Size = [SizeX, SizeY, SizeZ], Palette = [.. _palette],
            Runs = [], BlockCount = BlockCount, SavedAt = SavedAt, Micro = _micro.Count == 0 ? null : [],
            Definitions = Definitions is { Count: > 0 } ? Definitions : null,
            Lights = _lights.Count == 0 ? null : Lights().Select(l => new LightDto
                { X = l.Cell.X, Y = l.Cell.Y, Z = l.Cell.Z, Range = l.Range }).ToList()
        };
        for (int start = 0; start < _cells.Length;)
        {
            int end = start + 1;
            while (end < _cells.Length && _cells[end] == _cells[start]) end++;
            file.Runs.Add(new RunDto { PaletteIndex = _cells[start], Length = end - start });
            start = end;
        }

        foreach ((int block, ushort[] page) in _micro)
        {
            var bytes = new byte[PageLength * 2];
            Buffer.BlockCopy(page, 0, bytes, 0, bytes.Length);
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bytes);
            Cell local = Local(block);
            file.Micro!.Add(new PageDto { X = local.X, Y = local.Y, Z = local.Z, Data = output.ToArray() });
        }

        return JsonSerializer.Serialize(file);
    }

    /// <summary>Reads version 2 and both older structure layouts (runs, or a flat block list).</summary>
    public static VoxelClip FromJson(string json)
    {
        FileDto file;
        try
        {
            file = JsonSerializer.Deserialize<FileDto>(json, ReadOptions) ?? throw new InvalidDataException("Empty structure.");
        }
        catch (JsonException exception) { throw new InvalidDataException("Not a structure file.", exception); }

        if (file.Version > 2) throw new InvalidDataException("The structure is from a newer version.");
        if (file.Size is not { Length: 3 } size || !FitsLimit(size[0], size[1], size[2]))
            throw new InvalidDataException("Unsupported structure size.");
        int sx = size[0], sy = size[1], sz = size[2], volume = sx * sy * sz;
        var cells = new ushort[volume];
        var palette = new PaletteBuilder();

        if (file.Blocks is { } blocks)
        {
            if (blocks.Count != volume) throw new InvalidDataException("Block list does not match the size.");
            for (int x = 0; x < sx; x++)
            for (int z = 0; z < sz; z++)
            for (int y = 0; y < sy; y++)
            {
                string? id = blocks[(y * sz + z) * sx + x];
                if (!string.IsNullOrWhiteSpace(id)) cells[y + sy * (z + sz * x)] = palette.Index(id);
            }
            return Finish(palette, []);
        }

        if (file.Palette is not { Count: > 0 and <= 65536 } names || !string.IsNullOrEmpty(names[0]) || file.Runs is null)
            throw new InvalidDataException("Invalid palette or runs.");
        var remap = new ushort[names.Count];
        for (int index = 1; index < names.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(names[index])) throw new InvalidDataException("Empty palette entry.");
            remap[index] = palette.Index(names[index]);
        }

        int cursor = 0;
        foreach (RunDto? run in file.Runs)
        {
            if (run is null || run.Length <= 0 || run.Length > volume - cursor || (uint)run.PaletteIndex >= names.Count)
                throw new InvalidDataException("Invalid run.");
            cells.AsSpan(cursor, run.Length).Fill(remap[run.PaletteIndex]);
            cursor += run.Length;
        }
        if (cursor != volume) throw new InvalidDataException("Runs do not fill the structure.");

        var micro = new Dictionary<int, ushort[]>();
        int microCount = 0;
        foreach (PageDto? dto in file.Micro ?? [])
        {
            if (dto?.Data is null || (uint)dto.X >= sx || (uint)dto.Y >= sy || (uint)dto.Z >= sz)
                throw new InvalidDataException("Invalid microvoxel page.");
            var bytes = new byte[PageLength * 2];
            using (var gzip = new GZipStream(new MemoryStream(dto.Data), CompressionMode.Decompress))
            {
                if (gzip.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length || gzip.ReadByte() != -1)
                    throw new InvalidDataException("Invalid microvoxel page length.");
            }
            var page = new ushort[PageLength];
            Buffer.BlockCopy(bytes, 0, page, 0, bytes.Length);
            for (int index = 0; index < PageLength; index++)
            {
                if (page[index] == 0) continue;
                if (page[index] >= names.Count || ++microCount > MaxCells)
                    throw new InvalidDataException("Invalid microvoxel data.");
                page[index] = remap[page[index]];
            }
            if (!micro.TryAdd(dto.Y + sy * (dto.Z + sz * dto.X), page))
                throw new InvalidDataException("Duplicate microvoxel page.");
        }
        return Finish(palette, micro);

        VoxelClip Finish(PaletteBuilder built, Dictionary<int, ushort[]> pages)
        {
            var clip = new VoxelClip(sx, sy, sz, built.ToArray(), cells, pages)
            {
                Id = string.IsNullOrWhiteSpace(file.Id) ? Guid.NewGuid().ToString("N") : file.Id,
                Name = string.IsNullOrWhiteSpace(file.Name) ? "Structure" : file.Name.Trim(),
                SavedAt = file.SavedAt,
                Definitions = file.Definitions
            };
            foreach (LightDto? light in file.Lights ?? [])
            {
                if (light is null || (uint)light.X >= sx || (uint)light.Y >= sy || (uint)light.Z >= sz) continue;
                int index = light.Y + sy * (light.Z + sz * light.X);
                if (cells[index] != 0) clip._lights[index] = Math.Clamp(light.Range, 1, 16);
            }
            return clip;
        }
    }

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed class PaletteBuilder
    {
        private readonly List<string> _ids = [""];
        private readonly Dictionary<string, ushort> _indices = new(StringComparer.OrdinalIgnoreCase);

        public ushort Index(string id)
        {
            if (_indices.TryGetValue(id, out ushort index)) return index;
            if (_ids.Count > ushort.MaxValue) throw new InvalidDataException("Too many block types.");
            _indices[id] = index = (ushort)_ids.Count;
            _ids.Add(id);
            return index;
        }

        public string[] ToArray() => [.. _ids];
    }

    private sealed class FileDto
    {
        public int Version { get; set; }
        public string? Id { get; set; }
        public string? Name { get; set; }
        public int[]? Size { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string?>? Blocks { get; set; }
        public List<string>? Palette { get; set; }
        public List<RunDto>? Runs { get; set; }
        public int BlockCount { get; set; }
        public DateTime SavedAt { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<PageDto>? Micro { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<JsonElement>? Definitions { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<LightDto>? Lights { get; set; }
    }

    private sealed class LightDto
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public int Range { get; set; }
    }

    private sealed class RunDto
    {
        public int PaletteIndex { get; set; }
        public int Length { get; set; }
    }

    private sealed class PageDto
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public byte[]? Data { get; set; }
    }
}
