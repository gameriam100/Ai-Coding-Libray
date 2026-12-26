using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VoxelForge.Native;

/// <summary>
/// Orientation and tile colour of what gets placed. The selected block is always a
/// visible palette block; world cells use hidden variants identified by their ids.
/// </summary>
public partial class MainWindow
{
    private const int MaximumGhostCells = 8;
    private BlockOrientation _placementOrientation;
    private readonly Dictionary<string, Color> _tileColors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Id, Color Color), BitmapSource> _tileTextures = new();

    /// <summary>The block written to the world: the selection with its colour and orientation.</summary>
    private BlockDefinition PlacementBlock => GetPlacementBlock(SelectedBlock);

    // Placement loops ask once per cell, so the last answer is kept.
    private (BlockDefinition? Selected, BlockOrientation Orientation, Color Color, bool Maker, BlockDefinition? Result) _lastPlacement;

    private BlockDefinition GetPlacementBlock(BlockDefinition selected)
    {
        bool oriented = !_isBuildingCustomBlock && selected.Id == SelectedBlock.Id;
        BlockOrientation orientation = oriented ? _placementOrientation : default;
        Color color = TileColor(selected);
        var last = _lastPlacement;
        if (last.Result is not null && last.Result.IsDeleted == selected.IsDeleted && last.Selected == selected && last.Orientation == orientation &&
            last.Color == color && last.Maker == _isBuildingCustomBlock)
            return last.Result;

        BlockDefinition block = selected;
        if (IsColorTile(selected) && color != selected.Color)
            block = EnsureColorBlock(selected, color);
        block = EnsureOrientedBlock(block, orientation);
        _lastPlacement = (selected, orientation, color, _isBuildingCustomBlock, block);
        return block;
    }

    /// <summary>
    /// A custom block of another world, or a deleted one, is about to be placed: it
    /// belongs to this world again, so that its definition is saved with it.
    /// </summary>
    private void ReviveBlock(BlockDefinition block)
    {
        if (!block.IsDeleted || !block.IsCustom) return;
        BlockDefinition? source = block.BaseId is null ? block
            : _blocks.FirstOrDefault(item => item.Id.Equals(block.BaseId, StringComparison.OrdinalIgnoreCase));
        if (source is null) return;
        source.IsDeleted = block.IsDeleted = false;
        _paletteBlocksCache.Remove("custom");
        _paletteElementCache.Remove("custom");
        RefreshOrientedVariants();
        _glAtlasRevision++;
    }

    private static bool IsColorTile(BlockDefinition block) => block.Category == "color" && !block.IsHidden;

    private Color TileColor(BlockDefinition tile) =>
        IsColorTile(tile) && _tileColors.TryGetValue(tile.Id, out Color color) ? color : tile.Color;

    private BitmapSource DisplayTexture(BlockDefinition block)
    {
        Color color = TileColor(block);
        if (color == block.Color || block.OriginalSideTexture is null) return block.Texture!;
        if (!_tileTextures.TryGetValue((block.Id, color), out BitmapSource? texture))
            _tileTextures.Add((block.Id, color), texture = TintColorBlockTexture(block.OriginalSideTexture, color));
        return texture;
    }

    private void SetTileColor(BlockDefinition tile, Color color)
    {
        _tileColors[tile.Id] = color;
        _paletteBlocksCache.Remove("color");
        _paletteElementCache.Remove("color");
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(tile.Id);
        RefreshHotbar();
        ScheduleAutosave();
    }

    private void RestoreTileColors(List<ColorBlockTintDto> colors)
    {
        _tileColors.Clear();
        foreach (ColorBlockTintDto dto in colors.Take(32))
            if (dto?.Id is not null)
                _tileColors[dto.Id] = Color.FromRgb((byte)Math.Clamp(dto.R, 0, 255), (byte)Math.Clamp(dto.G, 0, 255), (byte)Math.Clamp(dto.B, 0, 255));
        _paletteBlocksCache.Remove("color");
        _paletteElementCache.Remove("color");
    }

    private BlockDefinition EnsureColorBlock(BlockDefinition source, Color color)
    {
        int count = _blocks.Count;
        BlockDefinition block = source.Id == SolidColorSource ? CreateSolidColorBlock(color) : CreateCustomColorBlock(source, color);
        if (_blocks.Count != count) _glAtlasRevision++;
        return block;
    }

    /// <summary>
    /// Maps a variant or colour block back to its palette block, taking over its
    /// orientation and tile colour. Returns null for blocks that have no palette block.
    /// </summary>
    private BlockDefinition? NormalizeHiddenBlock(BlockDefinition block)
    {
        BlockOrientation orientation = block.Orientation;
        if (block.BaseId is not null)
        {
            BlockDefinition? source = _blocks.FirstOrDefault(item => item.Id.Equals(block.BaseId, StringComparison.OrdinalIgnoreCase));
            if (source is null) return null;
            block = source;
            if (IsColorTile(block))
            {
                _tileColors[block.Id] = block.Color;
                _paletteElementCache.Remove("color");
            }
        }
        if (block.IsHidden)
        {
            BlockDefinition? tile = _blocks.FirstOrDefault(item => item.Id == block.ColorSourceId && IsColorTile(item));
            if (tile is not null)
            {
                _tileColors[tile.Id] = block.Color;
                _paletteElementCache.Remove("color");
                block = tile;
            }
        }
        _placementOrientation = orientation;
        return block;
    }

    private BlockDefinition VisibleBlock(BlockDefinition block) =>
        block.IsHidden ? NormalizeHiddenBlock(block) ?? block : block;

    /// <summary>Middle-click pick: restores the block, its orientation and its colour.</summary>
    private void PickBlock(BlockDefinition picked)
    {
        _placementOrientation = default;
        if (IsColorTile(picked))
        {
            _tileColors[picked.Id] = picked.Color;
            _paletteElementCache.Remove("color");
        }
        SelectBlock(picked.Id);
        RefreshHotbar();
        PopulateBlockPalette();
    }

    internal void RotatePlacement() => TransformPlacement(flip: false);

    internal void FlipPlacement() => TransformPlacement(flip: true);

    /// <summary>Lets the Structures mode take over R and F.</summary>
    partial void OnStructureTransformKey(bool flip, ref bool handled);

    private void TransformPlacement(bool flip)
    {
        // A structure or paste ghost takes R and F over.
        bool handled = false;
        OnStructureTransformKey(flip, ref handled);
        if (handled || _editorMode == "Structures" || _isBuildingCustomBlock) return;
        _placementOrientation = flip ? _placementOrientation.Flip() : _placementOrientation.Rotate();
        ShowStatus($"\u21BB {_placementOrientation.Rotation * 90}\u00B0{(_placementOrientation.Flipped ? "  \u21C5" : "")}");
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        RequestViewportRender();
    }

    /// <summary>Finds a saved block id, rebuilding variants and colour blocks on demand.</summary>
    private bool TryResolveBlock(string id, Dictionary<string, BlockDefinition> blocksById,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BlockDefinition? block)
    {
        block = null;
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (blocksById.TryGetValue(id, out block)) return true;
        if (BlockOrientation.TryParse(id, out string baseId, out BlockOrientation orientation))
        {
            if (!TryResolveBlock(baseId, blocksById, out BlockDefinition? source)) return false;
            block = EnsureOrientedBlock(source, orientation);
        }
        else if (BlockIds.TryParseColor(id, out string sourceId, out byte r, out byte g, out byte b))
        {
            Color color = Color.FromRgb(r, g, b);
            if (sourceId == SolidColorSource) block = CreateSolidColorBlock(color);
            else if (blocksById.TryGetValue(sourceId, out BlockDefinition? tile) && tile.Category == "color")
                block = CreateCustomColorBlock(tile, color);
            else return false;
            _glAtlasRevision++;
        }
        else return false;
        blocksById[id] = block;
        return true;
    }

    /// <summary>Returns the hidden variant, or the base itself when orienting changes nothing.</summary>
    private BlockDefinition EnsureOrientedBlock(BlockDefinition source, BlockOrientation orientation)
    {
        if (orientation.IsIdentity || source.BaseId is not null ||
            source.TopTexture is null || source.SideTexture is null || source.BottomTexture is null)
            return source;
        string id = orientation.Compose(source.Id);
        BlockDefinition? existing = _blocks.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.IsDeleted = source.IsDeleted;
            return existing;
        }

        var variant = new BlockDefinition(id, source.Name, source.Category, source.Color)
        {
            BaseId = source.Id,
            Orientation = orientation,
            IsCustom = source.IsCustom,
            IsDeleted = source.IsDeleted
        };
        if (!ApplyOrientation(source, variant)) return source;
        _blocks.Add(variant);
        _voxels.RegisterBlock(variant);
        _glAtlasRevision++;
        return variant;
    }

    /// <summary>Copies the oriented content of the base; false when it equals the base.</summary>
    private static bool ApplyOrientation(BlockDefinition source, BlockDefinition variant)
    {
        BlockOrientation orientation = variant.Orientation;
        byte[] top = TilePixels(source.TopTexture!), side = TilePixels(source.SideTexture!), bottom = TilePixels(source.BottomTexture!);
        (byte[] newTop, byte[] newSide, byte[] newBottom) = orientation.ApplyTiles(top, side, bottom);
        bool differs = !newTop.AsSpan().SequenceEqual(top) || !newSide.AsSpan().SequenceEqual(side) ||
            !newBottom.AsSpan().SequenceEqual(bottom);

        bool[]? shape = null;
        byte[]? materials = null;
        if (source.CustomShapeVoxels is { Length: 4096 } baseShape)
        {
            shape = orientation.Apply(baseShape);
            differs |= !shape.AsSpan().SequenceEqual(baseShape);
            if (source.CustomShapeMaterials is { Length: 4096 } baseMaterials)
            {
                materials = orientation.Apply(baseMaterials);
                for (int i = 0; i < 4096 && !differs; i++)
                    differs = baseShape[i] && materials[i] != baseMaterials[i];
            }
        }

        variant.Name = source.Name;
        variant.Color = source.Color;
        variant.ColorSourceId = source.ColorSourceId;
        variant.TopTexture = variant.OriginalTopTexture = TileBitmap(newTop);
        variant.SideTexture = variant.OriginalSideTexture = TileBitmap(newSide);
        variant.BottomTexture = variant.OriginalBottomTexture = TileBitmap(newBottom);
        variant.Texture = variant.SideTexture;
        // Keep the array instance when unchanged: baked shapes are cached by it.
        if (shape is null || variant.CustomShapeVoxels?.AsSpan().SequenceEqual(shape) != true)
            variant.CustomShapeVoxels = shape;
        variant.CustomShapeMaterials = materials;
        variant.CustomShapeColorIds = source.CustomShapeColorIds;
        return differs;
    }

    /// <summary>Rebuilds variants after their base textures, shape or tint changed.</summary>
    private void RefreshOrientedVariants()
    {
        _lastPlacement = default;
        var byId = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (BlockDefinition variant in _blocks)
        {
            if (variant.BaseId is null || !byId.TryGetValue(variant.BaseId, out BlockDefinition? source)) continue;
            variant.IsDeleted = source.IsDeleted;
            if (source.IsDeleted || source.TopTexture is null) continue;
            ApplyOrientation(source, variant);
            changed = true;
        }
        if (changed) _glAtlasRevision++;
    }

    private static byte[] TilePixels(BitmapSource source)
    {
        BitmapSource converted = source.Format == PixelFormats.Bgra32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[16 * 16 * 4];
        converted.CopyPixels(pixels, 16 * 4, 0);
        return pixels;
    }

    private static BitmapSource TileBitmap(byte[] pixels)
    {
        var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private bool NeedsBlockGhost => !_isBuildingCustomBlock &&
        (!_placementOrientation.IsIdentity || SelectedBlock.CustomShapeVoxels is { Length: 4096 });

    /// <summary>Adds a see-through, textured copy of the oriented block to the outline preview.</summary>
    private float[] WithBlockGhost(float[] outline, IEnumerable<Cell> cells)
    {
        if (!NeedsBlockGhost) return outline;
        Cell[] targets = cells.Distinct().Take(MaximumGhostCells).ToArray();
        if (targets.Length == 0) return outline;

        BlockDefinition block = PlacementBlock;
        BakedBlockShape shape = block.CustomShapeVoxels is { Length: 4096 } voxels
            ? BakedBlockShape.For(voxels, block.CustomShapeMaterials, block.CustomShapeColorIds)
            : BakedBlockShape.Cube;
        byte[][] tiles = [TilePixels(block.TopTexture!), TilePixels(block.BottomTexture!), TilePixels(block.SideTexture!)];
        Color[]? materialColors = shape.Materials?
            .Select(id => _blocks.FirstOrDefault(item => item.Id == id)?.Color ?? Colors.White).ToArray();

        var ghost = new List<float>();
        foreach (BakedQuad quad in shape.Quads)
        {
            int normal = quad.Face % 2 == 0 ? 1 : -1;
            float plane = quad.Plane / 16f + normal * 0.002f;
            for (int v = quad.V; v < quad.V + quad.Height; v++)
            for (int u = quad.U; u < quad.U + quad.Width; u++)
            {
                byte[] tile = tiles[quad.Face switch { 0 => 0, 1 => 1, _ => 2 }];
                int p = ((15 - v) * 16 + u) * 4;
                Color texel = materialColors is not null && quad.Material < materialColors.Length
                    ? materialColors[quad.Material]
                    : Color.FromRgb(tile[p + 2], tile[p + 1], tile[p]);
                float shade = quad.Face switch { 0 => 1f, 1 => 0.55f, 2 or 3 => 0.7f, _ => 0.85f };
                (int U, int V)[] corners = BakedChunkMesher.Corners[quad.Face];
                foreach (Cell cell in targets)
                foreach (int corner in (ReadOnlySpan<int>)[0, 1, 2, 0, 2, 3])
                {
                    float cu = (u + corners[corner].U) / 16f, cv = (v + corners[corner].V) / 16f;
                    (float x, float y, float z) = quad.Face switch
                    {
                        0 or 1 => (cu, plane, cv), 2 or 3 => (plane, cv, cu), _ => (cu, cv, plane)
                    };
                    ghost.AddRange([cell.X + x, cell.Y + y, cell.Z + z,
                        texel.R / 255f * shade, texel.G / 255f * shade, texel.B / 255f * shade, 0.62f]);
                }
            }
        }
        ghost.AddRange(outline);
        return ghost.ToArray();
    }
}
