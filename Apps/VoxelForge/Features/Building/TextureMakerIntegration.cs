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
        BlockPaletteTitle.Text = "Mine";
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(block.Id);
        RequestViewportRender();
        ScheduleAutosave();
        ShowStatus($"Created {block.Name}");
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
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"3D Maker failed: {exception}");
            // Never allow a UI event exception to terminate the editor. Keep the
            // original world snapshot available so the user can retry recovery.
            if (_worldBeforeBlockMaker is not null && !_isBuildingCustomBlock)
            {
                _isBuildingCustomBlock = true;
                if (!_customBlockPreviewTimer.IsEnabled) _customBlockPreviewTimer.Start();
                if (_isInteractive && !_interactiveMenuOpen) StartMovementFrames();
            }
            ShowStatus("3D Maker failed");
        }
    }

    private void EnterCustomBlockBuildChunk()
    {
        if (_isBuildingCustomBlock || !CanSwitchWorld()) return;
        CancelActiveVolumeGeneration();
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
        _editHistory.Clear();

        // The floor is the bottom face of the finished custom block. The
        // 16 buildable layers above it become the block's 16 voxel height.
        var floorCells = new List<KeyValuePair<Cell, BlockDefinition>>(256);
        for (int x = 0; x < 16; x++)
        for (int z = 0; z < 16; z++)
            floorCells.Add(new KeyValuePair<Cell, BlockDefinition>(new Cell(x, 0, z), floor));
        _voxels.ReplaceAll(floorCells);
        // The maker swaps the backing world without per-cell mutation callbacks.
        // Invalidate both hierarchy layers before picking the temporary workspace.
        _hierarchicalVoxelWorld.Clear();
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
        RenderCustomBlockPreview();
        ShowStatus("3D Maker · 16×16×16");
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
        foreach (var pair in MakerMicroCells())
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
        foreach (var pair in MakerMicroCells())
        {
            MicroCell cell = pair.Key;
            if ((uint)cell.X < 256 && (uint)cell.Y < 256 && (uint)cell.Z < 256)
                Paint((cell.Y / 16 * 16 + cell.Z / 16) * 16 + cell.X / 16, _materials.GetBlock(pair.Value).Color);
        }

        var materialCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _voxels)
            if (pair.Key.Y > 0) materialCounts[pair.Value.Id] = materialCounts.GetValueOrDefault(pair.Value.Id) + 1;
        foreach (var pair in MakerMicroCells())
        {
            BlockDefinition material = _materials.GetBlock(pair.Value);
            materialCounts[material.Id] = materialCounts.GetValueOrDefault(material.Id) + 1;
        }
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
                ShowStatus($"Created {block.Name}");
            }
            else
            {
                ShowStatus("Empty · not created");
            }

            _customBlockPreviewTimer.Stop();
            if (FindName("CustomBlockMakerPanel") is FrameworkElement makerPanel) makerPanel.Visibility = Visibility.Collapsed;
            if (FindName("BlockHomeScreen") is FrameworkElement homeScreen) homeScreen.Visibility = Visibility.Visible;
            CustomBlockMakerEmptyText.Visibility = Visibility.Visible;
            SetMakerColorScreen(false);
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

    /// <summary>
    /// Small voxels of the 16x16x16 maker room. A generated (compressed) page gives one
    /// cell: the maker only asks which blocks are filled and with what.
    /// </summary>
    private IEnumerable<KeyValuePair<MicroCell, ushort>> MakerMicroCells()
    {
        foreach (KeyValuePair<MicroCell, ushort> entry in _smallVoxels.EnumerateMaterializedCells())
            yield return entry;
        if (_smallVoxels.CaptureCompressedRegions().Count == 0) yield break;
        for (int page = 0; page < 4096; page++)
        {
            int x = (page & 15) * 16, y = (page >> 8) * 16, z = (page >> 4 & 15) * 16;
            var bounds = new MicroVoxelRegionBounds(x, y, z, x + 15, y + 15, z + 15);
            if (!_smallVoxels.HasCompressedRegionIn(bounds)) continue;
            for (int i = 0; i < 4096; i++)
            {
                var cell = new MicroCell(x + (i & 15), y + (i >> 8), z + (i >> 4 & 15));
                if (!_smallVoxels.TryGetValue(cell, out ushort material)) continue;
                yield return new(cell, material);
                break;
            }
        }
    }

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
        foreach (var pair in MakerMicroCells())
        {
            MicroCell cell = pair.Key;
            int x = cell.X / 16, y = cell.Y / 16, z = cell.Z / 16;
            if ((uint)x < 16 && (uint)y < 16 && (uint)z < 16)
            {
                occupied[(y * 16 + z) * 16 + x] = true;
                colors[(y * 16 + z) * 16 + x] = _materials.GetBlock(pair.Value).Color;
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
        return custom;
    }

}
