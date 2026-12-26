using Microsoft.Win32;
using System.Diagnostics;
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
    private ProjectDto CreateProjectDto(List<BlockDto>? blockSnapshot = null, bool includeBlocks = true)
    {
        // Well filled microvoxel pages are saved as patterns, which have no count problem.
        var (pages, single) = MicroPageCompactor.Split(_smallVoxels.CaptureMaterializedCells()
            .Select(p => (new Cell(p.Key.X, p.Key.Y, p.Key.Z), p.Value)));
        MicroVoxelRegionDescriptor[] regions = [.. _smallVoxels.CaptureCompressedRegions(), .. pages];
        MicroVoxelRegionArchiveRecord[] records =
            MicroVoxelRegionPersistenceCodec.Capture(regions, id => _materials.GetBlock(id).Id);
        // A deleted custom block that microvoxels still use keeps its definition.
        var used = records.SelectMany(r => r.MaterialPalette.Append(r.UniformMaterialId))
            .Concat(single.Select(p => _materials.GetBlock(p.Material).Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new ProjectDto
        {
            ChunkCount = 1,
            Blocks = blockSnapshot ?? (includeBlocks ? _voxels.Select(p => new BlockDto { X = p.Key.X, Y = p.Key.Y, Z = p.Key.Z, Id = p.Value.Id }).ToList() : []),
            SmallBlocks = single.Select(p => new SmallBlockDto
            {
                X = p.Cell.X, Y = p.Cell.Y, Z = p.Cell.Z, Id = _materials.GetBlock(p.Material).Id
            }).ToList(),
            MicroVoxelRegions = records.ToList(),
            BlockAttributes = _blockAttributes.Select(p => new BlockAttributeDto { X = p.Key.X, Y = p.Key.Y, Z = p.Key.Z, LightEnabled = p.Value.LightEnabled, LightRange = p.Value.LightRange }).ToList(),
            ColorBlockTints = _blocks.Where(b => b.Category == "color" && !b.IsHidden).Select(b => new ColorBlockTintDto { Id = b.Id, R = b.Color.R, G = b.Color.G, B = b.Color.B }).ToList(),
            CustomColorBlocks = _blocks.Where(b => b.Id.StartsWith("custom_color_", StringComparison.OrdinalIgnoreCase) && b.BaseId is null && !b.IsDeleted).Select(b => new CustomColorBlockDto { Id = b.Id, SourceId = b.ColorSourceId, R = b.Color.R, G = b.Color.G, B = b.Color.B }).ToList(),
            CustomTextureBlocks = _blocks.Where(b => b.Category == "custom" && b.BaseId is null && (!b.IsDeleted || used.Contains(b.Id))).Select(CustomTextureDto).ToList(),
            TileColors = _blocks.Where(IsColorTile).Select(b => { Color c = TileColor(b); return new ColorBlockTintDto { Id = b.Id, R = c.R, G = c.G, B = c.B }; }).ToList(),
            SelectedBlockId = SelectedBlock.Id,
            BrushMode = _brushMode, DrawingPlane = _drawingPlane, BrushShape = _brushShape, BrushSize = _brushSize,
            MirrorX = _mirrorX, MirrorY = _mirrorY,
            ConnectedBlocks = _connectedBlocks, SelectionA = _selectionA, SelectionB = _selectionB, SelectionVisible = _selectionVisible,
            MoveSpeed = _moveSpeed, MouseSensitivity = _mouseSensitivity, MouseSensitivityScaleVersion = 1, FieldOfView = _fieldOfView,
            BlockRange = _blockRange, InfiniteRange = _infiniteRange, NoClip = _noClip, TwoDMode = _twoDMode,
            PlaceSounds = _placeSounds, BreakSounds = _breakSounds, Particles = _particlesEnabled, EffectsVolume = _effectsVolume,
            CameraEye = new double[] { _cameraEye.X, _cameraEye.Y, _cameraEye.Z }, Yaw = _yaw, Pitch = _pitch,
            Favorites = _favoriteIds.ToList(), Recent = _recentIds.ToList(), ActiveTab = _activeTab,
            ExportName = ExportNameBox.Text
        };
    }

    private static CustomTextureBlockDto CustomTextureDto(BlockDefinition b) => new()
    {
        Id = b.Id, Name = b.Name,
        TopPixels = EncodeTexturePixels(b.TopTexture!),
        MiddlePixels = EncodeTexturePixels(b.SideTexture!),
        BottomPixels = EncodeTexturePixels(b.BottomTexture!),
        ShapeBits = EncodeCustomShapeBits(b.CustomShapeVoxels),
        ShapeMaterials = b.CustomShapeMaterials is null ? "" : Convert.ToBase64String(b.CustomShapeMaterials),
        ShapeColors = b.CustomShapeColorIds?.Select(id => id[^6..]).ToList() ?? []
    };

    private void ApplyProjectDto(ProjectDto dto)
    {
        dto.Blocks ??= [];
        dto.SmallBlocks ??= [];
        dto.MicroVoxelRegions ??= [];
        dto.BlockAttributes ??= [];
        dto.ColorBlockTints ??= [];
        dto.CustomColorBlocks ??= [];
        dto.TileColors ??= [];
        dto.CustomTextureBlocks ??= [];
        dto.CameraEye ??= [8, 5, 28];
        dto.Favorites ??= [];
        dto.Recent ??= [];
        if (dto.Blocks.Count > WorldLimits.MaxLoadBlocks || dto.SmallBlocks.Count > WorldLimits.MaxLoadSingleMicro ||
            dto.MicroVoxelRegions.Count > MicroVoxelRegionPersistenceCodec.MaximumRegionDescriptors)
            throw new InvalidDataException("The project contains too many blocks or compressed regions.");
        _loadSkipped = 0;
        // Nothing of the old world's tools may reach the new one.
        _selectionOperationCancellation?.Cancel();
        CancelActiveVolumeGeneration();
        CancelGhost();
        _curvePoints.Clear();
        // After startup the player's settings and quick access stay; the copies in the file
        // only matter for the first load, before settings.json and quick-access.json are read.
        PlayerState? player = _editorStateInitialized ? CapturePlayerState() : null;
        _loadingProject = true;
        try
        {
            foreach (BlockDefinition customBlock in _blocks.Where(block => block.IsCustom))
                customBlock.IsDeleted = true;
            // Keep one case-insensitive lookup across custom-block restoration and
            // the rest of project application, including custom color source IDs.
            var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
            foreach (CustomColorBlockDto custom in dto.CustomColorBlocks.Take(65536))
            {
                if (string.IsNullOrWhiteSpace(custom.Id) || string.IsNullOrWhiteSpace(custom.SourceId)) continue;
                if (custom.SourceId == SolidColorSource)
                {
                    int previousBlockCount = _blocks.Count;
                    CreateSolidColorBlock(Color.FromRgb((byte)Math.Clamp(custom.R, 0, 255), (byte)Math.Clamp(custom.G, 0, 255), (byte)Math.Clamp(custom.B, 0, 255)));
                    for (int i = previousBlockCount; i < _blocks.Count; i++)
                        blocksById[_blocks[i].Id] = _blocks[i];
                    continue;
                }
                if (!blocksById.TryGetValue(custom.SourceId, out BlockDefinition? source) ||
                    source.Category != "color") continue;
                Color tint = Color.FromRgb((byte)Math.Clamp(custom.R, 0, 255), (byte)Math.Clamp(custom.G, 0, 255), (byte)Math.Clamp(custom.B, 0, 255));
                BlockDefinition restored = CreateCustomColorBlock(source, tint);
                if (!string.Equals(restored.Id, custom.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A custom color block has an inconsistent identifier.");
                blocksById[restored.Id] = restored;
            }
            foreach (CustomTextureBlockDto custom in dto.CustomTextureBlocks.Take(8192))
                RestoreCustomTextureBlock(custom);

            // Add custom texture definitions restored above to the existing lookup.
            foreach (BlockDefinition block in _blocks)
                blocksById[block.Id] = block;
            MicroVoxelRegionDescriptor[] restoredMicroRegions =
                MicroVoxelRegionPersistenceCodec.Restore(dto.MicroVoxelRegions, id =>
                {
                    if (!TryResolveBlock(id, blocksById, out BlockDefinition? materialBlock))
                        throw new InvalidDataException($"This project uses an unknown microvoxel material: {id}.");
                    return _materials.GetId(materialBlock);
                });
            foreach (MicroVoxelRegionDescriptor descriptor in restoredMicroRegions)
            {
                MicroVoxelRegionBounds bounds = descriptor.Bounds;
                if (bounds.MinY < 0 || (long)bounds.MaxY >= (long)WorldHeight * 16 ||
                    Math.Abs((long)bounds.MinX) > (long)MaxHorizontalBlockCoordinate * 16 ||
                    Math.Abs((long)bounds.MaxX) > (long)MaxHorizontalBlockCoordinate * 16 ||
                    Math.Abs((long)bounds.MinZ) > (long)MaxHorizontalBlockCoordinate * 16 ||
                    Math.Abs((long)bounds.MaxZ) > (long)MaxHorizontalBlockCoordinate * 16)
                    throw new InvalidDataException("A compressed microvoxel region is outside the project world bounds.");
            }

            _collisionOccupancy.Clear();
            _smallVoxels.Clear();
            var loadedBlocks = new List<KeyValuePair<Cell, BlockDefinition>>(dto.Blocks.Count);
            foreach (var item in dto.Blocks)
            {
                if (item is null || !TryResolveBlock(item.Id, blocksById, out BlockDefinition? block))
                {
                    _loadSkipped++;
                    continue;
                }
                var cell = new Cell(item.X, item.Y, item.Z);
                if (InBounds(cell))
                    loadedBlocks.Add(new KeyValuePair<Cell, BlockDefinition>(cell, block));
                else _loadSkipped++;
            }
            _voxels.ReplaceAll(loadedBlocks);
            _blockAttributes.Clear();
            _attributeSelectedBlocks.Clear();
            _lightSourceCellsPendingRefresh.Clear();
            foreach (BlockAttributeDto item in dto.BlockAttributes.Take(WorldLimits.MaxLoadBlocks))
            {
                if (item is null || !item.LightEnabled) continue;
                var cell = new Cell(item.X, item.Y, item.Z);
                if (InBounds(cell) && _voxels.ContainsKey(cell))
                    _blockAttributes[cell] = new BlockAttributeState(true, Math.Clamp(item.LightRange, 1, 16));
            }
            // Resolve the runtime material ID once per distinct block type rather
            // than repeating the registry's string lookup for every microvoxel.
            var smallMaterialIds = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            foreach (SmallBlockDto item in dto.SmallBlocks)
            {
                if (item is null || !TryResolveBlock(item.Id, blocksById, out BlockDefinition? smallBlock) ||
                    item.Y < 0 || item.Y >= WorldHeight * 16)
                {
                    _loadSkipped++;
                    continue;
                }
                var baseCell = new Cell((int)Math.Floor(item.X / 16.0), (int)Math.Floor(item.Y / 16.0), (int)Math.Floor(item.Z / 16.0));
                if (!InBounds(baseCell)) continue;

                if (!smallMaterialIds.TryGetValue(item.Id, out ushort materialId))
                {
                    materialId = _materials.GetId(smallBlock);
                    smallMaterialIds.Add(item.Id, materialId);
                }
                _smallVoxels[new MicroCell(item.X, item.Y, item.Z)] = materialId;
            }
            // Materialized legacy cells and compressed descriptors share one
            // storage layer. The descriptor set was validated in full before
            // replacing the live world and is restored without per-region rebuilds.
            _smallVoxels.RestoreCompressedRegions(restoredMicroRegions, notifyRenderChunks: false);
            // Project replacement bypasses the per-cell mutation bridge. Drop both cached
            // hierarchy layers so the next editor query hydrates from the restored stores.
            _hierarchicalVoxelWorld.Clear();
            foreach (BlockDefinition colorBlock in _blocks.Where(b => b.Category == "color" && !b.IsDeleted && !b.IsHidden))
                ApplyColorBlockTint(colorBlock, Colors.White);
            foreach (ColorBlockTintDto tint in dto.ColorBlockTints.Take(32))
            {
                BlockDefinition? colorBlock = blocksById.TryGetValue(tint.Id, out BlockDefinition? tintCandidate) &&
                    tintCandidate.Category == "color" && !tintCandidate.IsDeleted ? tintCandidate : null;
                if (colorBlock is not null)
                    ApplyColorBlockTint(colorBlock, Color.FromRgb((byte)Math.Clamp(tint.R, 0, 255), (byte)Math.Clamp(tint.G, 0, 255), (byte)Math.Clamp(tint.B, 0, 255)));
            }
            foreach (CustomColorBlockDto custom in dto.CustomColorBlocks.Take(65536))
            {
                BlockDefinition? colorBlock = blocksById.TryGetValue(custom.Id, out BlockDefinition? customCandidate) &&
                    customCandidate.Category == "color" && !customCandidate.IsDeleted ? customCandidate : null;
                if (colorBlock is not null)
                    ApplyColorBlockTint(colorBlock, Color.FromRgb((byte)Math.Clamp(custom.R, 0, 255), (byte)Math.Clamp(custom.G, 0, 255), (byte)Math.Clamp(custom.B, 0, 255)));
            }
            RestoreTileColors(dto.TileColors);
            _placementOrientation = default;
            SelectedBlock = TryResolveBlock(dto.SelectedBlockId, blocksById, out BlockDefinition? selectedBlock)
                ? VisibleBlock(selectedBlock)
                : FindBlock("grass_block");
            RefreshOrientedVariants();
            _glAtlasRevision++;
            _brushMode = new[] { "Vanilla", "Drawing", "Paint" }.Contains(dto.BrushMode) ? dto.BrushMode : "Vanilla";
            _editorMode = BuildModeRules.RestoreEditorMode(null, _brushMode, false, dto.ConnectedBlocks);
            _selectionModeEnabled = false;
            _drawingPlane = dto.DrawingPlane == "Wall" ? "Wall" : "Floor";
            _brushShape = dto.BrushShape;
            _brushSize = Math.Clamp(dto.BrushSize, 1, 16);
            _mirrorX = dto.MirrorX; _mirrorY = dto.MirrorY; _connectedBlocks = dto.ConnectedBlocks;
            _selectionA = dto.SelectionA; _selectionB = dto.SelectionB; _selectionVisible = dto.SelectionVisible;
            _selectionPickMode = _selectionA is not null && _selectionB is not null ? 2 : 0;
            _moveSpeed = Math.Clamp(dto.MoveSpeed, 1, 10);
            _mouseSensitivity = dto.MouseSensitivityScaleVersion >= 1
                ? Math.Clamp(dto.MouseSensitivity, 0, 1)
                : Math.Clamp(dto.MouseSensitivity / 2.0, 0, 1);
            _fieldOfView = Math.Clamp(dto.FieldOfView, 50, 110); _blockRange = Math.Clamp(dto.BlockRange, 1, 64);
            _infiniteRange = dto.InfiniteRange; _noClip = dto.NoClip; _twoDMode = dto.TwoDMode; _smallBlocksMode = false;
            _placeSounds = dto.PlaceSounds; _breakSounds = dto.BreakSounds; _particlesEnabled = dto.Particles; _effectsVolume = Math.Clamp(dto.EffectsVolume, 0, 1);
            if (dto.CameraEye.Length == 3) _cameraEye = new Point3D(dto.CameraEye[0], dto.CameraEye[1], dto.CameraEye[2]);
            _hasInteractiveCameraPose = true;
            _yaw = dto.Yaw; _pitch = Math.Clamp(dto.Pitch, -1.52, 1.52);
            _favoriteIds.Clear();
            foreach (string id in dto.Favorites)
            {
                if (_favoriteIds.Count >= 9) break;
                if (blocksById.TryGetValue(id, out BlockDefinition? favorite) && favorite.BaseId is null && !favorite.IsHidden) _favoriteIds.Add(id);
            }
            _recentIds.Clear();
            foreach (string id in dto.Recent)
            {
                if (_recentIds.Count >= 9) break;
                if (blocksById.TryGetValue(id, out BlockDefinition? recent) && recent.BaseId is null && !recent.IsHidden) _recentIds.AddLast(id);
            }
            _activeTab = dto.ActiveTab == "export" ? "worlds" : new[] { "modes", "blocks", "brush", "selection", "structures", "waypoints", "attributes", "settings", "worlds", "keybinds" }.Contains(dto.ActiveTab) ? dto.ActiveTab : "blocks";
            ExportNameBox.Text = string.IsNullOrWhiteSpace(dto.ExportName) ? "my_chunk_build" : dto.ExportName;
            if (player is not null) RestorePlayerState(player);
            _editHistory.Clear(); _strokeUndoCaptured = false;
            _lightCellsEdited.Clear();
            _paletteBlocksCache.Clear();
            _paletteElementCache.Clear();
            RebuildWorldGuides();
            RebuildWorldVisuals();
            SyncUiFromState();
            UpdateSelectionAfterLoad();
            RenderQuickAccess();
            SwitchTab(_activeTab);
            UpdateCamera();
        }
        finally { _loadingProject = false; }
        ScheduleAutosave();
    }

}
