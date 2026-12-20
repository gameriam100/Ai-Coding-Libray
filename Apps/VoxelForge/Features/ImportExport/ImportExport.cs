using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void ExportBedrock_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "Bedrock structure (*.mcstructure)|*.mcstructure", FileName = SafeFileName(ExportNameBox.Text) + ".mcstructure" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var stream = File.Create(dialog.FileName);
            WriteBedrockStructure(stream);
            ShowStatus("Exported Bedrock structure.");
        }
        catch (Exception ex) { ShowStatus($"Bedrock export failed: {ex.Message}"); }
    }

    private void ExportJava_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "Java structure (*.nbt)|*.nbt", FileName = SafeFileName(ExportNameBox.Text) + ".nbt" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var raw = new MemoryStream();
            WriteJavaStructure(raw);
            raw.Position = 0;
            using var output = File.Create(dialog.FileName);
            using var gzip = new GZipStream(output, CompressionLevel.Optimal);
            raw.CopyTo(gzip);
            ShowStatus("Exported Java structure.");
        }
        catch (Exception ex) { ShowStatus($"Java export failed: {ex.Message}"); }
    }

    private readonly record struct StructureExportBounds(int MinX, int MinY, int MinZ, int SizeX, int SizeY, int SizeZ)
    {
        public long PositionCount => checked((long)SizeX * SizeY * SizeZ);
    }

    private StructureExportBounds GetStructureExportBounds()
    {
        if (_voxels.Count == 0)
            throw new InvalidOperationException("There are no full blocks to export.");
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        foreach (Cell cell in _voxels.EnumerateCells())
        {
            minX = Math.Min(minX, cell.X); minY = Math.Min(minY, cell.Y); minZ = Math.Min(minZ, cell.Z);
            maxX = Math.Max(maxX, cell.X); maxY = Math.Max(maxY, cell.Y); maxZ = Math.Max(maxZ, cell.Z);
        }
        return new StructureExportBounds(minX, minY, minZ,
            checked(maxX - minX + 1), checked(maxY - minY + 1), checked(maxZ - minZ + 1));
    }

    private void WriteBedrockStructure(Stream output)
    {
        StructureExportBounds bounds = GetStructureExportBounds();
        if (bounds.PositionCount > 6_000_000)
            throw new InvalidOperationException("Bedrock export is limited to 6 million positions inside the occupied block bounds.");
        int total = checked((int)bounds.PositionCount);

        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        void Byte(byte value) => writer.Write(value);
        void Int(int value) => writer.Write(value);
        void StringTag(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("NBT string is too long.");
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }
        void Named(byte type, string name) { Byte(type); StringTag(name); }

        var palette = new List<string> { "minecraft:air" };
        var paletteIndex = new Dictionary<string, int>(StringComparer.Ordinal) { ["minecraft:air"] = 0 };
        foreach (BlockDefinition block in _voxels.EnumerateBlocks())
        {
            string name = "minecraft:" + block.Id;
            if (!paletteIndex.ContainsKey(name))
            {
                paletteIndex[name] = palette.Count;
                palette.Add(name);
            }
        }

        Byte(10); StringTag("");
        Named(3, "format_version"); Int(1);
        Named(9, "size"); Byte(3); Int(3);
        Int(bounds.SizeX); Int(bounds.SizeY); Int(bounds.SizeZ);
        Named(10, "structure");
        Named(9, "block_indices"); Byte(9); Int(2);
        Byte(3); Int(total);
        for (int x = 0; x < bounds.SizeX; x++)
        for (int y = 0; y < bounds.SizeY; y++)
        for (int z = 0; z < bounds.SizeZ; z++)
        {
            var cell = new Cell(bounds.MinX + x, bounds.MinY + y, bounds.MinZ + z);
            int paletteId = _voxels.TryGetValue(cell, out BlockDefinition? block)
                ? paletteIndex["minecraft:" + block.Id] : 0;
            Int(paletteId);
        }
        Byte(3); Int(total);
        for (int i = 0; i < total; i++) Int(-1);
        Named(9, "entities"); Byte(10); Int(0);
        Named(10, "palette");
        Named(10, "default");
        Named(9, "block_palette"); Byte(10); Int(palette.Count);
        foreach (string name in palette)
        {
            Named(8, "name"); StringTag(name);
            Named(10, "states"); Byte(0);
            Named(3, "version"); Int(18168865);
            Byte(0);
        }
        Named(10, "block_position_data"); Byte(0);
        Byte(0); Byte(0); Byte(0);
        Named(9, "structure_world_origin"); Byte(3); Int(3);
        Int(bounds.MinX); Int(bounds.MinY); Int(bounds.MinZ);
        Byte(0);
        writer.Flush();
    }

    private void WriteJavaStructure(Stream output)
    {
        StructureExportBounds bounds = GetStructureExportBounds();
        if (bounds.PositionCount > 1_100_000)
            throw new InvalidOperationException("Java export is limited to 1.1 million positions inside the occupied block bounds.");
        int total = checked((int)bounds.PositionCount);

        using var writer = new JavaNbtWriter(output, leaveOpen: true);
        var palette = new List<string> { "minecraft:air" };
        var paletteIndex = new Dictionary<string, int>(StringComparer.Ordinal) { ["minecraft:air"] = 0 };
        foreach (BlockDefinition block in _voxels.EnumerateBlocks())
        {
            string id = "minecraft:" + block.Id;
            if (!paletteIndex.ContainsKey(id))
            {
                paletteIndex[id] = palette.Count;
                palette.Add(id);
            }
        }

        writer.Byte(10); writer.String("");
        writer.NamedInt("DataVersion", 5136);
        writer.NamedIntList("size", [bounds.SizeX, bounds.SizeY, bounds.SizeZ]);
        writer.NamedListHeader("palette", 10, palette.Count);
        foreach (string name in palette)
        {
            writer.NamedString("id", name);
            writer.Byte(0);
        }
        writer.NamedListHeader("blocks", 10, total);
        for (int y = 0; y < bounds.SizeY; y++)
        for (int z = 0; z < bounds.SizeZ; z++)
        for (int x = 0; x < bounds.SizeX; x++)
        {
            var cell = new Cell(bounds.MinX + x, bounds.MinY + y, bounds.MinZ + z);
            int state = _voxels.TryGetValue(cell, out BlockDefinition? block)
                ? paletteIndex["minecraft:" + block.Id] : 0;
            writer.NamedIntList("pos", [x, y, z]);
            writer.NamedInt("state", state);
            writer.Byte(0);
        }
        writer.NamedListHeader("entities", 10, 0);
        writer.Byte(0);
        writer.Flush();
    }

    private void ImportPackZip_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Minecraft resource pack (*.mcpack;*.zip)|*.mcpack;*.zip|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var archive = ZipFile.OpenRead(dialog.FileName);
            var images = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries.Where(x => x.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(x.Name)))
                images[NormalizePackName(entry.FullName)] = ReadBitmap(entry.Open());
            var terrainEntry = archive.Entries.FirstOrDefault(x => x.FullName.EndsWith("terrain_texture.json", StringComparison.OrdinalIgnoreCase));
            var terrainIndex = terrainEntry is null ? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) : ReadTerrainTextureIndex(new StreamReader(terrainEntry.Open()).ReadToEnd());
            ApplyResourceTextures(images, terrainIndex, Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex) { ResourcePackStatus.Text = ex.Message; ShowStatus("Resource pack import failed."); }
    }

    private void ImportPackFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select extracted Minecraft resource pack folder" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var images = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(dialog.FolderName, "*.png", SearchOption.AllDirectories))
                images[NormalizePackName(Path.GetRelativePath(dialog.FolderName, file))] = ReadBitmap(File.OpenRead(file));
            var terrainFile = Directory.EnumerateFiles(dialog.FolderName, "terrain_texture.json", SearchOption.AllDirectories).FirstOrDefault();
            var terrainIndex = terrainFile is null ? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) : ReadTerrainTextureIndex(File.ReadAllText(terrainFile));
            ApplyResourceTextures(images, terrainIndex, new DirectoryInfo(dialog.FolderName).Name);
        }
        catch (Exception ex) { ResourcePackStatus.Text = ex.Message; ShowStatus("Resource pack import failed."); }
    }

    private static string NormalizePackName(string path) => path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    private static Dictionary<string, List<string>> ReadTerrainTextureIndex(string json)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("texture_data", out var data) && !doc.RootElement.TryGetProperty("textureData", out data)) return result;
            foreach (var item in data.EnumerateObject())
            {
                var refs = new List<string>();
                CollectTextureReferences(item.Value, refs);
                if (refs.Count > 0) result[item.Name] = refs.Select(NormalizePackName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
        catch { }
        return result;
    }

    private static void CollectTextureReferences(JsonElement element, List<string> references)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value)) references.Add(value);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CollectTextureReferences(item, references);
                break;
            case JsonValueKind.Object:
                if (element.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
                    CollectTextureReferences(path, references);
                else if (element.TryGetProperty("textures", out var textures))
                    CollectTextureReferences(textures, references);
                else
                    foreach (var item in element.EnumerateObject()) CollectTextureReferences(item.Value, references);
                break;
        }
    }

    private static BitmapSource ReadBitmap(Stream stream)
    {
        using (stream)
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("The texture image is empty.");
            var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            int sourceWidth = converted.PixelWidth, sourceHeight = converted.PixelHeight;
            if (sourceWidth <= 0 || sourceHeight <= 0) throw new InvalidDataException("The texture image has invalid dimensions.");
            int sourceStride = sourceWidth * 4;
            var sourcePixels = new byte[sourceStride * sourceHeight];
            converted.CopyPixels(sourcePixels, sourceStride, 0);

            // Match the original canvas draw with imageSmoothingEnabled=false:
            // every resource-pack image is sampled onto the app's 16x16 pixel grid.
            const int size = 16;
            var pixels = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int sx = Math.Clamp((int)Math.Floor((x + 0.5) * sourceWidth / size), 0, sourceWidth - 1);
                int sy = Math.Clamp((int)Math.Floor((y + 0.5) * sourceHeight / size), 0, sourceHeight - 1);
                System.Buffer.BlockCopy(sourcePixels, sy * sourceStride + sx * 4, pixels, (y * size + x) * 4, 4);
            }
            var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
            bitmap.Freeze();
            return bitmap;
        }
    }

    private ImageBrush PixelPreviewBrush(BitmapSource bitmap)
    {
        if (_pixelPreviewBrushCache.TryGetValue(bitmap, out var cached)) return cached;
        var brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
        _pixelPreviewBrushCache[bitmap] = brush;
        return brush;
    }

    private static BitmapSource? FindPackTexture(Dictionary<string, BitmapSource> images, Dictionary<string, List<string>> terrainIndex, IEnumerable<string> aliases)
    {
        var aliasList = aliases.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.ToLowerInvariant()).Distinct().ToList();
        var references = aliasList.SelectMany(alias => terrainIndex.TryGetValue(alias, out var refs) ? refs : Enumerable.Empty<string>()).ToList();
        foreach (var reference in references)
        {
            string clean = NormalizePackName(reference).Replace(".png", "", StringComparison.OrdinalIgnoreCase).TrimStart('.');
            if (clean.StartsWith("textures/", StringComparison.OrdinalIgnoreCase)) clean = clean[9..];
            var match = images.Where(pair =>
            {
                string path = pair.Key.Replace(".png", "", StringComparison.OrdinalIgnoreCase);
                return path.EndsWith(clean, StringComparison.OrdinalIgnoreCase) || path.EndsWith("/" + clean, StringComparison.OrdinalIgnoreCase);
            }).OrderBy(pair => PackTextureRank(pair.Key)).FirstOrDefault();
            if (!string.IsNullOrEmpty(match.Key)) return match.Value;
        }

        foreach (string alias in aliasList)
        {
            var match = images.Where(pair => Path.GetFileNameWithoutExtension(pair.Key).Equals(alias, StringComparison.OrdinalIgnoreCase))
                .OrderBy(pair => PackTextureRank(pair.Key)).FirstOrDefault();
            if (!string.IsNullOrEmpty(match.Key)) return match.Value;
        }
        return null;
    }

    private static int PackTextureRank(string path)
    {
        if (path.Contains("assets/minecraft/textures/block/", StringComparison.OrdinalIgnoreCase)) return 0;
        if (path.Contains("textures/blocks/", StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private void ApplyResourceTextures(Dictionary<string, BitmapSource> images, Dictionary<string, List<string>> terrainIndex, string packName)
    {
        _pixelPreviewBrushCache.Clear();
        _paletteElementCache.Clear();
        int loaded = 0;
        BitmapSource? Find(params string[] aliases) => FindPackTexture(images, terrainIndex, aliases);

        var grass = FindBlock("grass_block");
        var grassTop = Find("grass_block_top", "grass_top");
        var grassSide = Find("grass_block_side", "grass_side", "grass_side_carried");
        var dirt = Find("dirt");
        if (grassTop is not null) { grass.TopTexture = grassTop; loaded++; }
        if (grassSide is not null) { grass.SideTexture = grassSide; grass.Texture = grassSide; loaded++; }
        if (dirt is not null) { grass.BottomTexture = dirt; loaded++; }

        var terrainAliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["stone"] = ["stone"], ["dirt"] = ["dirt"], ["sand"] = ["sand"],
            ["sandstone"] = ["sandstone_top", "sandstone_normal", "sandstone"],
            ["cobblestone"] = ["cobblestone"], ["andesite"] = ["andesite"],
            ["diorite"] = ["diorite"], ["granite"] = ["granite"],
            ["snow_block"] = ["snow", "snow_block"], ["red_sand"] = ["red_sand"]
        };
        foreach (var block in _blocks.Where(b => b.Category == "terrain" && b.Id != "grass_block"))
        {
            if (!terrainAliases.TryGetValue(block.Id, out var aliases)) continue;
            var texture = Find(aliases);
            if (texture is null) continue;
            block.Texture = block.TopTexture = block.SideTexture = block.BottomTexture = texture;
            loaded++;
        }

        var colorAliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["light_gray"] = ["light_gray", "silver"], ["gray"] = ["gray", "grey"],
            ["magenta"] = ["magenta", "light_purple"]
        };
        foreach (var block in _blocks.Where(b => b.Category is "wool" or "concrete"))
        {
            string color = block.Id.EndsWith("_wool", StringComparison.Ordinal) ? block.Id[..^5] : block.Id[..^9];
            var names = colorAliases.TryGetValue(color, out var alternatives) ? alternatives : [color];
            var aliases = block.Category == "wool"
                ? names.SelectMany(name => new[] { $"{name}_wool", $"wool_colored_{name}", $"{name}_wool_carried", $"wool_{name}" }).ToArray()
                : names.SelectMany(name => new[] { $"{name}_concrete", $"concrete_{name}" }).ToArray();
            var texture = Find(aliases);
            if (texture is null) continue;
            block.Texture = block.TopTexture = block.SideTexture = block.BottomTexture = texture;
            loaded++;
        }

        _resourcePackName = packName;
        ResourcePackStatus.Text = loaded > 0
            ? $"{packName}: loaded {loaded} texture slots. Missing files keep their previous textures."
            : $"{packName}: no matching block textures found.";
        if (loaded > 0) { _glAtlasRevision++; RebuildWorldVisuals(); }
        PopulateBlockPalette(forceRebuild: true); RenderQuickAccess();
        SelectedBlockPreview.Background = PixelPreviewBrush(SelectedBlock.Texture!);
        ShowStatus(loaded > 0 ? $"Loaded {loaded} Minecraft textures." : "No supported textures found.");
    }

    private void ResetPack_Click(object sender, RoutedEventArgs e)
    {
        var defaults = CreateBlockRegistry().ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var block in _blocks)
        {
            if (!defaults.TryGetValue(block.Id, out var original)) continue;
            block.Texture = original.Texture;
            block.TopTexture = original.TopTexture;
            block.SideTexture = original.SideTexture;
            block.BottomTexture = original.BottomTexture;
        }
        _resourcePackName = "Built-in textures";
        ResourcePackStatus.Text = "Using built-in textures.";
        _glAtlasRevision++;
        RebuildWorldVisuals(); PopulateBlockPalette(forceRebuild: true); RenderQuickAccess();
        ShowStatus("Restored built-in textures.");
    }

}
