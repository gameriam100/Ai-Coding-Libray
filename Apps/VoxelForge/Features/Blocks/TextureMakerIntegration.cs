using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void OpenTextureMaker_Click(object sender, RoutedEventArgs e)
    {
        var editor = new TextureMakerWindow { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is not TextureMakerResult result)
            return;

        BlockDefinition block = AddCustomTextureBlock(
            "custom_texture_" + Guid.NewGuid().ToString("N"),
            result.Name,
            result.Top,
            result.Middle,
            result.Bottom);
        _glAtlasRevision++;
        _paletteBlocksCache.Remove("custom");
        _paletteElementCache.Remove("custom");
        _activeCategory = "custom";
        BlockHomeScreen.Visibility = Visibility.Collapsed;
        BlockPaletteScreen.Visibility = Visibility.Visible;
        BlockPaletteTitle.Text = "Custom Blocks";
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(block.Id);
        RequestViewportRender();
        ScheduleAutosave();
        ShowStatus($"Created custom block '{block.Name}'. Built-in blocks and textures were not changed.");
    }

    private void OpenCustomBlockMaker_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_isBuildingCustomBlock)
            {
                EnterCustomBlockBuildChunk();
                return;
            }

            FinishCustomBlockBuildChunk();
        }
        catch (Exception ex)
        {
            // Never allow a UI event exception to terminate the editor. Keep the
            // original world snapshot available so the user can retry recovery.
            ShowStatus($"3D Block Maker failed: {ex.Message}");
        }
    }

    private void EnterCustomBlockBuildChunk()
    {
        if (_isBuildingCustomBlock) return;
        CancelActiveEditStroke();
        if (_isInteractive)
        {
            var finalMotion = StopMovementFrames(retainLatestCamera: true);
            if (finalMotion is PlayerMotionSnapshot latest)
            {
                _cameraEye = latest.Eye;
                _yaw = latest.Yaw;
                _pitch = latest.Pitch;
            }
        }

        _worldBeforeBlockMaker = CreateProjectDto();
        _isBuildingCustomBlock = true;
        _autosaveTimer.Stop();
        _currentProjectPath = null;
        _voxels.Clear();
        _smallVoxels.Clear();
        _blockAttributes.Clear();
        _collisionOccupancy.Clear();
        _undo.Clear(); _redo.Clear(); _smallUndo.Clear(); _smallRedo.Clear();

        // The floor is the bottom face of the finished custom block. The
        // 16 buildable layers above it become the block's 16 voxel height.
        BlockDefinition floor = FindBlock("grass_block");
        var floorCells = new List<KeyValuePair<Cell, BlockDefinition>>(256);
        for (int x = 0; x < 16; x++)
        for (int z = 0; z < 16; z++)
            floorCells.Add(new KeyValuePair<Cell, BlockDefinition>(new Cell(x, 0, z), floor));
        _voxels.ReplaceAll(floorCells);
        _cameraEye = new Point3D(8, PlayerEyeHeight + 1.5, 8);
        _focus = new Point3D(8, 5, 8);
        _distance = 22;
        _yaw = 0.78;
        _pitch = 0.48;
        ClampCameraToWorld();
        UpdateCamera();
        RebuildWorldVisuals();
        UpdateSelectionInfo();
        UpdateStats();
        SetCustomBlockMakerButtonText("Leave and Create 3D Block");
        ShowStatus("3D Block Maker: build inside the 16 × 16 × 16 chunk. Its floor becomes the block's bottom face.");
        if (_isInteractive && !_interactiveMenuOpen) StartMovementFrames();
    }

    private void FinishCustomBlockBuildChunk()
    {
        if (!_isBuildingCustomBlock || _worldBeforeBlockMaker is null) return;
        CancelActiveEditStroke();
        if (_isInteractive)
        {
            var finalMotion = StopMovementFrames(retainLatestCamera: true);
            if (finalMotion is PlayerMotionSnapshot latest)
            {
                _cameraEye = latest.Eye;
                _yaw = latest.Yaw;
                _pitch = latest.Pitch;
            }
        }

        var shape = new bool[4096];
        // The chunk floor is the bottom face of the resulting block.
        // Every full-size block expands to its complete 16x16x16 microvoxel volume.
        foreach (var pair in _voxels)
        {
            Cell cell = pair.Key;
            if (cell.X < 0 || cell.X >= 16 || cell.Z < 0 || cell.Z >= 16 || cell.Y < 0 || cell.Y >= 16) continue;
            for (int my = 0; my < 16; my++)
            for (int mz = 0; mz < 16; mz++)
            for (int mx = 0; mx < 16; mx++)
                shape[(((cell.Y * 16 + my) * 16 + (cell.Z * 16 + mz)) * 16) + cell.X * 16 + mx] = true;
        }
        foreach (var pair in _smallVoxels)
        {
            MicroCell cell = pair.Key;
            int x = cell.X, y = cell.Y, z = cell.Z;
            if (x < 0 || x >= 256 || z < 0 || z >= 256 || y < 0 || y >= 256) continue;
            shape[(y * 16 + z) * 16 + x] = true;
        }

        ProjectDto savedWorld = _worldBeforeBlockMaker;
        _autosaveTimer.Stop();

        // Restore the user's world before registering/rendering the new shape.
        // Retain the snapshot until restoration succeeds, so a failure can be
        // reported without silently discarding the only copy of the original.
        _isBuildingCustomBlock = false;
        ApplyProjectDto(savedWorld);
        _worldBeforeBlockMaker = null;

        try
        {
            if (shape.Any(occupied => occupied))
            {
                BlockDefinition template = FindBlock("grass_block");
                BlockDefinition block = AddCustomTextureBlock(
                    "custom_texture_" + Guid.NewGuid().ToString("N"),
                    "Custom 3D Block",
                    template.TopTexture ?? template.Texture!,
                    template.SideTexture ?? template.Texture!,
                    template.BottomTexture ?? template.Texture!);
                block.CustomShapeVoxels = shape;
                _glAtlasRevision++;
                _paletteBlocksCache.Clear();
                _paletteElementCache.Clear();
                _activeCategory = "custom";
                BlockHomeScreen.Visibility = Visibility.Visible;
                BlockPaletteScreen.Visibility = Visibility.Collapsed;
                PopulateBlockPalette(forceRebuild: true);
                SelectBlock(block.Id);
                ShowStatus($"Created '{block.Name}' from the 16 × 16 × 16 build chunk.");
            }
            else
            {
                ShowStatus("The custom block was empty, so no block was created.");
            }

            SetCustomBlockMakerButtonText("Enter 3D Block Menu");
            RebuildWorldVisuals();
            UpdateSelectionInfo();
            UpdateStats();
            RequestViewportRender();
            ScheduleAutosave();
        }
        finally
        {
            _autosaveTimer.Start();
            if (_isInteractive && !_interactiveMenuOpen) StartMovementFrames();
        }
    }

    private void SetCustomBlockMakerButtonText(string text)
    {
        if (FindName("MainMenuBlockMakerButton") is Button mainButton) mainButton.Content = text;
        if (FindName("BlocksMenuBlockMakerButton") is Button blocksButton) blocksButton.Content = text;
    }

    private void EditCustomBlockGeometry(string id)
    {
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (block is null) return;
        var editor = new CustomBlockMakerWindow(block.Name, block.CustomShapeVoxels) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is not CustomBlockMakerResult result) return;
        if (!result.Voxels.Any(occupied => occupied))
        {
            ShowStatus("A custom block must contain at least one voxel.");
            return;
        }
        block.Name = result.Name.Length > 32 ? result.Name[..32] : result.Name;
        block.CustomShapeVoxels = (bool[])result.Voxels.Clone();
        RefreshCustomBlock(block, $"Updated 3D geometry for '{block.Name}'.");
    }

    private BlockDefinition AddCustomTextureBlock(
        string id, string name, BitmapSource top, BitmapSource middle, BitmapSource bottom)
    {
        BlockDefinition? existing = _blocks.FirstOrDefault(block => block.Id == id);
        if (existing is not null)
        {
            existing.IsDeleted = false;
            existing.TopTexture = top;
            existing.SideTexture = middle;
            existing.BottomTexture = bottom;
            existing.Texture = middle;
            existing.OriginalTopTexture = top;
            existing.OriginalSideTexture = middle;
            existing.OriginalBottomTexture = bottom;
            return existing;
        }

        string safeName = string.IsNullOrWhiteSpace(name) ? "Custom Block" : name.Trim();
        if (safeName.Length > 32) safeName = safeName[..32];
        var custom = new BlockDefinition(id, safeName, "custom", Colors.White)
        {
            IsCustom = true,
            Texture = middle,
            TopTexture = top,
            SideTexture = middle,
            BottomTexture = bottom,
            OriginalTopTexture = top,
            OriginalSideTexture = middle,
            OriginalBottomTexture = bottom
        };
        _blocks.Add(custom);
        _voxels.RegisterBlock(custom);
        _blockLayerBases[custom.Id] = (_blocks.Count - 1) * 3;
        return custom;
    }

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

        List<Cell> occupiedCells = _voxels
            .Where(pair => string.Equals(pair.Value.Id, id, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .ToList();
        if (occupiedCells.Count > 0)
        {
            _voxels.RemoveMany(occupiedCells);
            foreach (Cell cell in occupiedCells)
            {
                _collisionOccupancy.ClearOccupied(cell);
                _blockAttributes.Remove(cell);
                _attributeSelectedBlocks.Remove(cell);
                _lightSourceCellsPendingRefresh.Remove(cell);
            }
        }

        List<MicroCell> smallCells = _smallVoxels
            .Where(pair => string.Equals(pair.Value.Id, id, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .ToList();
        foreach (MicroCell cell in smallCells)
            RemoveSmallVoxel(cell);
        if (smallCells.Count > 0)
            RefreshChunksForMicroCells(smallCells);

        block.IsDeleted = true;
        _favoriteIds.Remove(id);
        _recentIds.Remove(id);
        if (SelectedBlock.Id == id)
            SelectedBlock = FindBlock("grass_block");

        // Keep the runtime type slot reserved: voxel snapshots and RLE storage use
        // stable numeric IDs. Deleted custom slots are hidden and never reused.
        _undo.Clear();
        _redo.Clear();
        _smallUndo.Clear();
        _smallRedo.Clear();
        _paletteBlocksCache.Clear();
        _paletteElementCache.Clear();
        _glAtlasRevision++;
        RenderQuickAccess();
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(SelectedBlock.Id);
        RequestViewportRender();
        ScheduleAutosave();
        ShowStatus($"Deleted custom block '{block.Name}' and removed {occupiedCells.Count + smallCells.Count:N0} placed instances. Built-in blocks were left unchanged.");
    }
}
