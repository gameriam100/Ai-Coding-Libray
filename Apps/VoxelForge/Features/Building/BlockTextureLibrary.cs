using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace VoxelForge.Native;

internal static class BlockTextureLibrary
{
    private const int TileSize = 16;
    private static readonly string[] TextureNames =
    [
        "autumn_bottom", "autumn_side", "autumn_top",
        "classic_bottom", "classic_side", "classic_top",
        "frost_bottom", "frost_side", "frost_top",
        "limestone_bottom", "limestone_side", "limestone_top",
        "marble_bottom", "marble_side", "marble_top",
        "meadow_bottom", "meadow_side", "meadow_top",
        "moonstone_bottom", "moonstone_side", "moonstone_top",
        "mycelium_bottom", "mycelium_side", "mycelium_top",
        "slate_bottom", "slate_side", "slate_top",
        "stone_bottom", "stone_side", "stone_top"
    ];

    private static readonly Lazy<IReadOnlyDictionary<string, BitmapSource>> Cache = new(Load);

    public static BitmapSource Get(string family, string face)
    {
        string key = $"{family}_{face}";
        if (!Cache.Value.TryGetValue(key, out BitmapSource? texture))
            throw new KeyNotFoundException($"Unknown built-in block texture '{key}'.");
        return texture;
    }

    private static IReadOnlyDictionary<string, BitmapSource> Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Textures", "block_texture_atlas_16x16.png");
        if (!File.Exists(path))
            throw new FileNotFoundException("The built-in 16x16 block texture atlas was not packaged with VoxelForge.", path);

        var atlas = new BitmapImage();
        atlas.BeginInit();
        atlas.CacheOption = BitmapCacheOption.OnLoad;
        atlas.UriSource = new Uri(path, UriKind.Absolute);
        atlas.EndInit();
        atlas.Freeze();

        if (atlas.PixelWidth != TileSize * TextureNames.Length || atlas.PixelHeight != TileSize)
            throw new InvalidDataException($"Expected a {TileSize * TextureNames.Length}x{TileSize} block texture strip, got {atlas.PixelWidth}x{atlas.PixelHeight}.");

        var textures = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        for (int i = 0; i < TextureNames.Length; i++)
        {
            var tile = new CroppedBitmap(atlas, new Int32Rect(i * TileSize, 0, TileSize, TileSize));
            tile.Freeze();
            textures.Add(TextureNames[i], tile);
        }

        
        string naturePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Textures", "block_nature_atlas_16x16.png");
        if (!File.Exists(naturePath))
            throw new FileNotFoundException("The updated nature block texture atlas was not packaged with VoxelForge.", naturePath);

        var natureAtlas = new BitmapImage();
        natureAtlas.BeginInit();
        natureAtlas.CacheOption = BitmapCacheOption.OnLoad;
        natureAtlas.UriSource = new Uri(naturePath, UriKind.Absolute);
        natureAtlas.EndInit();
        natureAtlas.Freeze();

        string[] natureTextureNames =
        [
            "classic_bottom", "classic_side", "classic_top",
            "meadow_bottom", "meadow_side", "meadow_top",
            "frost_bottom", "frost_side", "frost_top",
            "autumn_bottom", "autumn_side", "autumn_top",
            "mycelium_bottom", "mycelium_side", "mycelium_top"
        ];

        if (natureAtlas.PixelWidth != TileSize * natureTextureNames.Length || natureAtlas.PixelHeight != TileSize)
            throw new InvalidDataException($"Expected a {TileSize * natureTextureNames.Length}x{TileSize} nature texture strip, got {natureAtlas.PixelWidth}x{natureAtlas.PixelHeight}.");

        for (int i = 0; i < natureTextureNames.Length; i++)
        {
            var tile = new CroppedBitmap(natureAtlas, new Int32Rect(i * TileSize, 0, TileSize, TileSize));
            tile.Freeze();
            textures[natureTextureNames[i]] = tile;
        }

        string colorPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Textures", "block_color_atlas_16x16.png");
        if (!File.Exists(colorPath))
            throw new FileNotFoundException("The color block texture atlas was not packaged with VoxelForge.", colorPath);
        var colorAtlas = new BitmapImage();
        colorAtlas.BeginInit();
        colorAtlas.CacheOption = BitmapCacheOption.OnLoad;
        colorAtlas.UriSource = new Uri(colorPath, UriKind.Absolute);
        colorAtlas.EndInit();
        colorAtlas.Freeze();
        string[] colorTextureNames =
        [
            "plain_top", "plain_side", "plain_bottom",
            "speckle_top", "speckle_side", "speckle_bottom",
            "bricks_top", "bricks_side", "bricks_bottom",
            "tiles_top", "tiles_side", "tiles_bottom",
            "weave_top", "weave_side", "weave_bottom"
        ];
        if (colorAtlas.PixelWidth != TileSize * colorTextureNames.Length || colorAtlas.PixelHeight != TileSize)
            throw new InvalidDataException($"Expected a {TileSize * colorTextureNames.Length}x{TileSize} color block texture strip, got {colorAtlas.PixelWidth}x{colorAtlas.PixelHeight}.");
        for (int i = 0; i < colorTextureNames.Length; i++)
        {
            var tile = new CroppedBitmap(colorAtlas, new Int32Rect(i * TileSize, 0, TileSize, TileSize));
            tile.Freeze();
            textures[colorTextureNames[i]] = tile;
        }
        return textures;
    }
}
