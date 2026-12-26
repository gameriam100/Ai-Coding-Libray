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

public partial class MainWindow : Window
{
    private ImageBrush PixelPreviewBrush(BitmapSource bitmap)
    {
        if (_pixelPreviewBrushCache.TryGetValue(bitmap, out ImageBrush? cached)) return cached;
        var brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
        _pixelPreviewBrushCache[bitmap] = brush;
        return brush;
    }

    /// <summary>Shows a block picture with hard pixels. The mode on the brush alone is ignored here, the element needs it.</summary>
    private T ShowPixels<T>(T target, BitmapSource bitmap) where T : Border
    {
        RenderOptions.SetBitmapScalingMode(target, BitmapScalingMode.NearestNeighbor);
        target.Background = PixelPreviewBrush(bitmap);
        return target;
    }

    private static List<BlockDefinition> CreateBlockRegistry()
    {
        var list = new List<BlockDefinition>();
        list.Add(CreateTexturedBlock("grass_block", "Grass Block", "terrain", "classic", Color.FromRgb(94, 157, 52)));
        list.Add(CreateTexturedBlock("stone", "Stone", "terrain", "stone", Color.FromRgb(146, 151, 158)));

        var dirt = new BlockDefinition("dirt", "Dirt", "terrain", Color.FromRgb(134, 96, 67));
        dirt.Texture = dirt.TopTexture = dirt.SideTexture = dirt.BottomTexture = BlockTextureLibrary.Get("classic", "bottom");
        list.Add(dirt);
        AddBlock(list, "sand", "Sand", "terrain", "#d8c47a", "sand");
        AddBlock(list, "sandstone", "Sandstone", "terrain", "#d6c18b", "sandstone");
        AddBlock(list, "cobblestone", "Cobblestone", "terrain", "#777b7d", "cobblestone");
        AddBlock(list, "andesite", "Andesite", "terrain", "#858989", "andesite");
        AddBlock(list, "diorite", "Diorite", "terrain", "#c8c7c0", "diorite");
        AddBlock(list, "granite", "Granite", "terrain", "#ad8177", "granite");
        AddBlock(list, "snow_block", "Snow", "terrain", "#eff5fa", "snow");
        AddBlock(list, "red_sand", "Red Sand", "terrain", "#bd6639", "red_sand");

        var colors = new (string Id, string Name, string Hex)[]
        {
            ("white", "White", "#e9ecec"), ("light_gray", "Light Gray", "#8e8e86"),
            ("gray", "Gray", "#3e4447"), ("black", "Black", "#1d1d21"),
            ("brown", "Brown", "#724728"), ("red", "Red", "#a12722"),
            ("orange", "Orange", "#f07613"), ("yellow", "Yellow", "#f8c627"),
            ("lime", "Lime", "#70b919"), ("green", "Green", "#546d1b"),
            ("cyan", "Cyan", "#158991"), ("light_blue", "Light Blue", "#3ab3da"),
            ("blue", "Blue", "#35399d"), ("purple", "Purple", "#792aac"),
            ("magenta", "Magenta", "#bd44b3"), ("pink", "Pink", "#ed8dac")
        };
        foreach (var item in colors)
            AddBlock(list, $"{item.Id}_wool", $"{item.Name} Wool", "wool", item.Hex, "wool");
        foreach (var item in colors)
            AddBlock(list, $"{item.Id}_concrete", $"{item.Name} Concrete", "concrete", item.Hex, "concrete");

        // Append new IDs after every legacy block so saved voxel type indices
        // remain stable for worlds created by earlier VoxelForge versions.
        AddTexturedBlock(list, "meadow_grass_block", "Meadow Grass", "terrain", "meadow", Color.FromRgb(122, 190, 65));
        AddTexturedBlock(list, "frost_grass_block", "Frost Grass", "terrain", "frost", Color.FromRgb(181, 218, 211));
        AddTexturedBlock(list, "autumn_grass_block", "Autumn Grass", "terrain", "autumn", Color.FromRgb(205, 139, 43));
        AddTexturedBlock(list, "mycelium_block", "Mycelium", "terrain", "mycelium", Color.FromRgb(133, 112, 145));
        AddTexturedBlock(list, "slate", "Slate", "terrain", "slate", Color.FromRgb(83, 101, 119));
        AddTexturedBlock(list, "marble", "Marble", "terrain", "marble", Color.FromRgb(229, 226, 218));
        AddTexturedBlock(list, "limestone", "Limestone", "terrain", "limestone", Color.FromRgb(210, 198, 161));
        AddTexturedBlock(list, "moonstone", "Moonstone", "terrain", "moonstone", Color.FromRgb(83, 84, 143));
        AddColorBlock(list, "plain_color", "Color Block", "plain");
        AddColorBlock(list, "speckle_color", "Speckle", "speckle");
        AddColorBlock(list, "bricks_color", "Bricks", "bricks");
        AddColorBlock(list, "tiles_color", "Tiles", "tiles");
        AddColorBlock(list, "weave_color", "Weave", "weave");
        return list;
    }

    private static void AddColorBlock(List<BlockDefinition> list, string id, string name, string family)
    {
        var block = new BlockDefinition(id, name, "color", Colors.White);
        block.OriginalTopTexture = BlockTextureLibrary.Get(family, "top");
        block.OriginalSideTexture = BlockTextureLibrary.Get(family, "side");
        block.OriginalBottomTexture = BlockTextureLibrary.Get(family, "bottom");
        block.TopTexture = block.OriginalTopTexture;
        block.SideTexture = block.OriginalSideTexture;
        block.BottomTexture = block.OriginalBottomTexture;
        block.Texture = block.SideTexture;
        list.Add(block);
    }

    private static void AddTexturedBlock(List<BlockDefinition> list, string id, string name, string category, string family, Color color) =>
        list.Add(CreateTexturedBlock(id, name, category, family, color));

    private static BlockDefinition CreateTexturedBlock(string id, string name, string category, string family, Color color)
    {
        var block = new BlockDefinition(id, name, category, color);
        block.TopTexture = BlockTextureLibrary.Get(family, "top");
        block.SideTexture = BlockTextureLibrary.Get(family, "side");
        block.BottomTexture = BlockTextureLibrary.Get(family, "bottom");
        block.Texture = block.SideTexture;
        block.OriginalTopTexture = block.TopTexture;
        block.OriginalSideTexture = block.SideTexture;
        block.OriginalBottomTexture = block.BottomTexture;
        return block;
    }

    private static void AddBlock(List<BlockDefinition> list, string id, string name, string category, string baseHex, string textureType)
    {
        var color = ParseHexColor(baseHex);
        var block = new BlockDefinition(id, name, category, color);
        block.Texture = MakeTexture(textureType, baseHex);
        block.TopTexture = block.SideTexture = block.BottomTexture = block.Texture;
        list.Add(block);
    }


    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private sealed class BlockDefinition(string id, string name, string category, Color color)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public string Category { get; } = category;
        public Color Color { get; set; } = color;
        public string ColorSourceId { get; set; } = id;
        public BitmapSource? Texture { get; set; }
        public BitmapSource? OriginalTopTexture { get; set; }
        public BitmapSource? OriginalSideTexture { get; set; }
        public BitmapSource? OriginalBottomTexture { get; set; }
        public BitmapSource? TopTexture { get; set; }
        public BitmapSource? SideTexture { get; set; }
        public BitmapSource? BottomTexture { get; set; }
        public bool IsCustom { get; set; }
        public bool[]? CustomShapeVoxels { get; set; }
        public byte[]? CustomShapeMaterials { get; set; }
        public string[]? CustomShapeColorIds { get; set; }
        public bool IsDeleted { get; set; }
        /// <summary>Set only on hidden orientation variants.</summary>
        public string? BaseId { get; set; }
        public BlockOrientation Orientation { get; set; }
        /// <summary>Variants and colour values never appear in palettes or lists.</summary>
        public bool IsHidden => BaseId is not null || Id.StartsWith(BlockIds.ColorPrefix, StringComparison.OrdinalIgnoreCase);
        public override string ToString() => Name;
    }

}
