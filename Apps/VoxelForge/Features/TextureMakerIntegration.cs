using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private readonly DispatcherTimer _customBlockPreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private string _customBlockName = "Custom 3D Block";
    private long _customBlockPreviewLastVoxelRevision = -1;
    private Point3D _focusBeforeBlockMaker;
    private double _distanceBeforeBlockMaker;
    private bool _hasBlockMakerCameraSnapshot;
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
            if (_isBuildingCustomBlock && !ReferenceEquals(sender, CustomBlockFinishButton))
            {
                OpenMenuSection("maker");
                return;
            }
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
            if (_worldBeforeBlockMaker is not null && !_isBuildingCustomBlock)
            {
                _isBuildingCustomBlock = true;
                if (!_customBlockPreviewTimer.IsEnabled) _customBlockPreviewTimer.Start();
                if (_isInteractive && !_interactiveMenuOpen) StartMovementFrames();
            }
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
        _focusBeforeBlockMaker = _focus;
        _distanceBeforeBlockMaker = _distance;
        _hasBlockMakerCameraSnapshot = true;
        _customBlockPreviewLastVoxelRevision = -1;
        _customBlockName = "Custom 3D Block";
        if (FindName("CustomBlockNameBox") is TextBox nameBox) nameBox.Text = _customBlockName;
        if (FindName("CustomBlockMakerPanel") is FrameworkElement makerPanel) makerPanel.Visibility = Visibility.Visible;
        if (FindName("BlockHomeScreen") is FrameworkElement homeScreen) homeScreen.Visibility = Visibility.Collapsed;
        if (FindName("BlockPaletteScreen") is FrameworkElement paletteScreen) paletteScreen.Visibility = Visibility.Collapsed;
        CustomBlockMakerEmptyText.Visibility = Visibility.Collapsed;
        if (FindName("BlocksMenuBlockMakerButton") is Button blocksEntry) blocksEntry.Visibility = Visibility.Collapsed;
        OpenMenuSection("maker");
        _customBlockPreviewTimer.Tick -= CustomBlockPreviewTimer_Tick;
        _customBlockPreviewTimer.Tick += CustomBlockPreviewTimer_Tick;
        _customBlockPreviewTimer.Start();
        _isBuildingCustomBlock = true;
        BlockDefinition floor = CreateSolidColorBlock(Colors.White);
        _glAtlasRevision++;
        SelectBlock(floor.Id);
        _autosaveTimer.Stop();
        // Keep the active project path: the temporary maker chunk is not a new project.
        _voxels.Clear();
        _smallVoxels.Clear();
        _blockAttributes.Clear();
        _collisionOccupancy.Clear();
        _undo.Clear(); _redo.Clear(); _smallUndo.Clear(); _smallRedo.Clear();

        // The floor is the bottom face of the finished custom block. The
        // 16 buildable layers above it become the block's 16 voxel height.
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
        SetCustomBlockMakerButtonText("Open 3D Maker");
        RenderCustomBlockPreview();
        ShowStatus("3D Block Maker: pick colors under Blocks and build inside the 16 × 16 × 16 chunk. Its floor becomes the block's bottom face.");
        if (_isInteractive && !_interactiveMenuOpen) StartMovementFrames();
    }

    private void FinishCustomBlockBuildChunk()
    {
        if (!_isBuildingCustomBlock || _worldBeforeBlockMaker is null) return;
        CancelActiveEditStroke();
        if (FindName("CustomBlockNameBox") is TextBox nameBox)
            _customBlockName = string.IsNullOrWhiteSpace(nameBox.Text) ? "Custom 3D Block" : nameBox.Text.Trim();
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

        // CustomShapeVoxels is a 16x16x16 occupancy grid (4096 entries).
        // A normal chunk block occupies one shape cell; microvoxels are grouped
        // into the corresponding 1/16-sized shape cell before indexing.
        var shape = new bool[16 * 16 * 16];
        foreach (var pair in _voxels)
        {
            Cell cell = pair.Key;
            if ((uint)cell.X >= 16 || (uint)cell.Y >= 16 || (uint)cell.Z >= 16) continue;
            shape[(cell.Y * 16 + cell.Z) * 16 + cell.X] = true;
        }
        foreach (var pair in _smallVoxels)
        {
            MicroCell cell = pair.Key;
            if ((uint)cell.X >= 256 || (uint)cell.Y >= 256 || (uint)cell.Z >= 256) continue;
            int x = cell.X / 16;
            int y = cell.Y / 16;
            int z = cell.Z / 16;
            shape[(y * 16 + z) * 16 + x] = true;
        }

        var colors = new List<Color>();
        var voxelColors = new byte[16 * 16 * 16];
        void Paint(int index, Color color)
        {
            int slot = colors.IndexOf(color);
            if (slot < 0 && colors.Count < 255) { slot = colors.Count; colors.Add(color); }
            voxelColors[index] = (byte)Math.Max(0, slot);
        }
        foreach (var pair in _voxels)
        {
            Cell cell = pair.Key;
            if ((uint)cell.X < 16 && (uint)cell.Y < 16 && (uint)cell.Z < 16)
                Paint((cell.Y * 16 + cell.Z) * 16 + cell.X, pair.Value.Color);
        }
        foreach (var pair in _smallVoxels)
        {
            MicroCell cell = pair.Key;
            if ((uint)cell.X < 256 && (uint)cell.Y < 256 && (uint)cell.Z < 256)
                Paint((cell.Y / 16 * 16 + cell.Z / 16) * 16 + cell.X / 16, pair.Value.Color);
        }

        var materialCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _voxels)
            if (pair.Key.Y > 0) materialCounts[pair.Value.Id] = materialCounts.GetValueOrDefault(pair.Value.Id) + 1;
        foreach (var pair in _smallVoxels)
            materialCounts[pair.Value.Id] = materialCounts.GetValueOrDefault(pair.Value.Id) + 1;
        string customMaterialId = materialCounts.Count == 0
            ? "grass_block"
            : materialCounts.OrderByDescending(item => item.Value).First().Key;

        ProjectDto savedWorld = _worldBeforeBlockMaker;
        _autosaveTimer.Stop();

        // Restore the user's world before registering/rendering the new shape.
        // Retain the snapshot until restoration succeeds, so a failure can be
        // reported without silently discarding the only copy of the original.
        _isBuildingCustomBlock = false;
        ApplyProjectDto(savedWorld);
        _worldBeforeBlockMaker = null;
        if (_hasBlockMakerCameraSnapshot)
        {
            _focus = _focusBeforeBlockMaker;
            _distance = _distanceBeforeBlockMaker;
            _hasBlockMakerCameraSnapshot = false;
            UpdateCamera();
        }

        try
        {
            if (shape.Any(occupied => occupied))
            {
                string[] colorIds = colors.Select(color => CreateSolidColorBlock(color).Id).ToArray();
                var counts = new int[colorIds.Length];
                for (int i = 0; i < shape.Length; i++)
                    if (shape[i]) counts[voxelColors[i]]++;
                BlockDefinition template = FindBlock(colorIds[Array.IndexOf(counts, counts.Max())]);
                string blockName = string.IsNullOrWhiteSpace(_customBlockName) ? "Custom 3D Block" : _customBlockName.Trim();
                BlockDefinition block = AddCustomTextureBlock(
                    "custom_texture_" + Guid.NewGuid().ToString("N"),
                    blockName,
                    template.TopTexture ?? template.Texture!,
                    template.SideTexture ?? template.Texture!,
                    template.BottomTexture ?? template.Texture!);
                block.CustomShapeVoxels = shape;
                block.CustomShapeMaterials = voxelColors;
                block.CustomShapeColorIds = colorIds;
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

            _customBlockPreviewTimer.Stop();
            if (FindName("CustomBlockMakerPanel") is FrameworkElement makerPanel) makerPanel.Visibility = Visibility.Collapsed;
            if (FindName("BlockHomeScreen") is FrameworkElement homeScreen) homeScreen.Visibility = Visibility.Visible;
            if (FindName("BlocksMenuBlockMakerButton") is Button blocksEntry) blocksEntry.Visibility = Visibility.Visible;
            CustomBlockMakerEmptyText.Visibility = Visibility.Visible;
            SetMakerColorScreen(false);
            SetCustomBlockMakerButtonText("Enter 3D Block Maker");
            OpenMenuSection("blocks");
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

    private void CustomBlockPreviewTimer_Tick(object? sender, EventArgs e) => RenderCustomBlockPreview();

    private void RenderCustomBlockPreview()
    {
        if (!_isBuildingCustomBlock || FindName("CustomBlockPreviewImage") is not Image preview) return;
        if (_customBlockPreviewLastVoxelRevision == _voxelRevision) return;
        if (FindName("CustomBlockNameBox") is TextBox nameBox)
            _customBlockName = string.IsNullOrWhiteSpace(nameBox.Text) ? "Custom 3D Block" : nameBox.Text.Trim();
        var occupied = new bool[4096];
        var colors = new Color[4096];
        foreach (var pair in _voxels)
        {
            Cell cell = pair.Key;
            if ((uint)cell.X < 16 && (uint)cell.Y < 16 && (uint)cell.Z < 16)
                {
                occupied[(cell.Y * 16 + cell.Z) * 16 + cell.X] = true;
                colors[(cell.Y * 16 + cell.Z) * 16 + cell.X] = pair.Value.Color;
            }
        }
        foreach (var pair in _smallVoxels)
        {
            MicroCell cell = pair.Key;
            int x = cell.X / 16, y = cell.Y / 16, z = cell.Z / 16;
            if ((uint)x < 16 && (uint)y < 16 && (uint)z < 16)
            {
                occupied[(y * 16 + z) * 16 + x] = true;
                colors[(y * 16 + z) * 16 + x] = pair.Value.Color;
            }
        }
        const double unit = 7.0;
        Point Project(int x, int y, int z) => new(125 + (x - z) * unit, 95 + (x + z) * unit * 0.48 - y * unit);
        var drawing = new DrawingGroup();
        using (DrawingContext dc = drawing.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(16, 27, 40)), null, new Rect(0, 0, 250, 190));
            var cells = new List<(int X, int Y, int Z)>();
            for (int y = 0; y < 16; y++)
            for (int z = 0; z < 16; z++)
            for (int x = 0; x < 16; x++)
                if (occupied[(y * 16 + z) * 16 + x]) cells.Add((x, y, z));
            cells.Sort((a, b) => (a.X + a.Y + a.Z).CompareTo(b.X + b.Y + b.Z));
            var edgePen = new Pen(new SolidColorBrush(Color.FromArgb(95, 10, 20, 30)), 0.45);
            void Face(Point a, Point b, Point c, Point d, Brush brush)
            {
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    g.BeginFigure(a, true, true);
                    g.LineTo(b, true, false); g.LineTo(c, true, false); g.LineTo(d, true, false);
                }
                geometry.Freeze(); dc.DrawGeometry(brush, edgePen, geometry);
            }
            foreach (var cell in cells)
            {
                int x = cell.X, y = cell.Y, z = cell.Z;
                Color color = colors[(y * 16 + z) * 16 + x];
                Brush Shade(double f) => new SolidColorBrush(Color.FromRgb((byte)(color.R * f), (byte)(color.G * f), (byte)(color.B * f)));
                bool Has(int ax, int ay, int az) => (uint)ax < 16 && (uint)ay < 16 && (uint)az < 16 && occupied[(ay * 16 + az) * 16 + ax];
                if (!Has(x, y + 1, z)) Face(Project(x,y+1,z), Project(x+1,y+1,z), Project(x+1,y+1,z+1), Project(x,y+1,z+1), Shade(1));
                if (!Has(x + 1, y, z)) Face(Project(x+1,y,z), Project(x+1,y+1,z), Project(x+1,y+1,z+1), Project(x+1,y,z+1), Shade(0.65));
                if (!Has(x, y, z + 1)) Face(Project(x,y,z+1), Project(x+1,y,z+1), Project(x+1,y+1,z+1), Project(x,y+1,z+1), Shade(0.8));
            }
        }
        preview.Source = new DrawingImage(drawing);
        _customBlockPreviewLastVoxelRevision = _voxelRevision;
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
        block.CustomShapeMaterials = (byte[]?)block.CustomShapeMaterials?.Clone();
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
