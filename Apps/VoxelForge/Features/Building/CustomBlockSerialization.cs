using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void RestoreCustomTextureBlock(CustomTextureBlockDto dto)
    {
        if (dto is null || string.IsNullOrWhiteSpace(dto.Id) ||
            !dto.Id.StartsWith("custom_texture_", StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            BitmapSource top = DecodeTexturePixels(dto.TopPixels);
            BitmapSource middle = DecodeTexturePixels(dto.MiddlePixels);
            BitmapSource bottom = DecodeTexturePixels(dto.BottomPixels);
            BlockDefinition restored = AddCustomTextureBlock(dto.Id, dto.Name, top, middle, bottom);
            restored.CustomShapeVoxels = DecodeCustomShapeBits(dto.ShapeBits);
            restored.CustomShapeMaterials = null;
            restored.CustomShapeColorIds = null;
            if (!string.IsNullOrEmpty(dto.ShapeMaterials) && dto.ShapeColors is { Count: > 0 and <= 255 })
            {
                byte[] voxelColors = Convert.FromBase64String(dto.ShapeMaterials);
                if (voxelColors.Length != 4096 || voxelColors.Any(slot => slot >= dto.ShapeColors.Count))
                    throw new InvalidDataException("A custom block has invalid colors.");
                restored.CustomShapeColorIds = dto.ShapeColors.Select(hex => CreateSolidColorBlock(ParseHexColor(hex)).Id).ToArray();
                restored.CustomShapeMaterials = voxelColors;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or ArgumentException)
        {
            // Ignore a malformed custom texture record without losing the rest of the project.
        }
    }

    private static string EncodeCustomShapeBits(bool[]? shape)
    {
        if (shape is not { Length: 4096 }) return string.Empty;
        byte[] packed = new byte[512];
        for (int i = 0; i < shape.Length; i++)
            if (shape[i]) packed[i >> 3] |= (byte)(1 << (i & 7));
        return Convert.ToBase64String(packed);
    }

    private static bool[]? DecodeCustomShapeBits(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        if (encoded.Length > 1024) throw new InvalidDataException("A custom block shape is too large.");
        byte[] packed = Convert.FromBase64String(encoded);
        if (packed.Length != 512) throw new InvalidDataException("A custom block shape has an invalid size.");
        var shape = new bool[4096];
        for (int i = 0; i < shape.Length; i++)
            shape[i] = (packed[i >> 3] & (1 << (i & 7))) != 0;
        return shape;
    }

    private static string EncodeTexturePixels(BitmapSource source)
    {
        BitmapSource converted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        if (converted.PixelWidth != 16 || converted.PixelHeight != 16)
            throw new InvalidDataException("Custom block textures must be 16x16 pixels.");
        byte[] pixels = new byte[16 * 16 * 4];
        converted.CopyPixels(pixels, 16 * 4, 0);
        return Convert.ToBase64String(pixels);
    }

    private static BitmapSource DecodeTexturePixels(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > 2048)
            throw new InvalidDataException("A saved custom block texture has an invalid encoded length.");
        byte[] pixels = Convert.FromBase64String(encoded);
        if (pixels.Length != 16 * 16 * 4)
            throw new InvalidDataException("A saved custom block texture has an invalid pixel length.");
        var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private void DeleteCustomBlock(string id)
    {
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (block is null) return;

        // Orientation variants go with their base block.
        BlockDefinition[] variants = _blocks.Where(item => string.Equals(item.BaseId, id, StringComparison.OrdinalIgnoreCase)).ToArray();
        var ids = variants.Select(item => item.Id).Append(id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<Cell> occupiedCells = _voxels
            .Where(pair => ids.Contains(pair.Value.Id))
            .Select(pair => pair.Key)
            .ToList();
        if (occupiedCells.Count > 0)
        {
            List<Cell> removedCells = RemoveVoxelsBatch(occupiedCells);
            RefreshChunksForCells(removedCells);
        }

        var changedRegions = new List<MicroVoxelRegionBounds>();
        var removedMaterials = variants.Append(block).Select(item => _materials.GetId(item)).ToHashSet();
        List<MicroVoxelRegionDescriptor> remaining = MicroPageCompactor.Without(
            _smallVoxels.CaptureCompressedRegions(), removedMaterials, changedRegions);
        if (changedRegions.Count > 0)
        {
            _smallVoxels.RestoreCompressedRegions(remaining);
            _voxelRevision++;
            RefreshChunksForCompressedMicroRegions(changedRegions, immediateBuild: true);
        }

        List<MicroCell> smallCells = _smallVoxels.CaptureMaterializedCells()
            .Where(pair => ids.Contains(_materials.GetBlock(pair.Value).Id))
            .Select(pair => pair.Key)
            .ToList();
        foreach (MicroCell cell in smallCells)
            RemoveSmallVoxel(cell);
        if (smallCells.Count > 0)
            RefreshChunksForMicroCells(smallCells);

        block.IsDeleted = true;
        foreach (BlockDefinition variant in variants) variant.IsDeleted = true;
        _favoriteIds.Remove(id);
        _recentIds.Remove(id);
        // Its slots would otherwise bring it back with the next placing.
        bool slotsChanged = false;
        for (int i = 0; i < HotbarSize; i++)
            if (HotbarSlots[i] is string slot && ids.Contains(slot))
            {
                HotbarSlots[i] = null;
                slotsChanged = true;
            }
        if (slotsChanged)
        {
            try { File.WriteAllText(HotbarPath, JsonSerializer.Serialize(HotbarSlots)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine($"Hotbar not saved: {exception}");
            }
            RefreshHotbar();
        }
        if (SelectedBlock.Id == id)
            SelectedBlock = FindBlock("grass_block");

        // Keep the runtime type slot reserved: voxel snapshots and RLE storage use
        // stable numeric IDs. Deleted custom slots are hidden and never reused.
        _editHistory.Clear();
        _paletteBlocksCache.Clear();
        _paletteElementCache.Clear();
        _glAtlasRevision++;
        RenderQuickAccess();
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(SelectedBlock.Id);
        RequestViewportRender();
        ScheduleAutosave();
        ShowStatus("Deleted");
    }

}
