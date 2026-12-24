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
    private void SetVoxel(Cell cell, BlockDefinition block)
    {
        if (!InBounds(cell)) return;
        // A full-size block owns the entire 16³ microcell volume. Replacing or
        // restoring a large block therefore removes any microvoxels in that cell.
        RemoveSmallVoxelsInBlock(cell);
        if (_voxels.TryGetValue(cell, out var existing) && existing.Id == block.Id) return;
        if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
        _attributeSelectedBlocks.Remove(cell);
        _voxels[cell] = block;
        _collisionOccupancy.SetOccupied(cell);
        if (block.CustomShapeVoxels is { Length: 4096 } customShape)
            _customShapeCollision.Set(cell, customShape);
        else
            _customShapeCollision.Remove(cell);
        var key = GetRenderChunkKey(cell);
        bool chunkWasPresent = _cellsByChunk.ContainsKey(key) || _smallCellsByChunk.ContainsKey(key);
        AddCellToChunkIndex(key, cell);
        if (!chunkWasPresent)
        {
            _chunkManifestRevision++;
            _chunkBuildQueueDirty = true;
        }
        _voxelRevision++;
        _lastPreviewSignature = null;
    }

    private bool SetVoxelChanged(Cell cell, BlockDefinition block)
    {
        bool different = !_voxels.TryGetValue(cell, out var current) || current.Id != block.Id;
        if (different) SetVoxel(cell, block);
        return different;
    }

    private List<Cell> SetVoxelsBatch(IEnumerable<KeyValuePair<Cell, BlockDefinition>> updates)
    {
        var pending = new Dictionary<Cell, BlockDefinition>();
        foreach (KeyValuePair<Cell, BlockDefinition> update in updates)
        {
            Cell cell = update.Key;
            BlockDefinition block = update.Value;
            if (!InBounds(cell)) continue;

            if (_voxels.TryGetValue(cell, out BlockDefinition? existing) && existing.Id == block.Id)
                pending.Remove(cell);
            else
                pending[cell] = block;
        }

        if (pending.Count == 0) return new List<Cell>();

        foreach (Cell cell in pending.Keys)
        {
            RemoveSmallVoxelsInBlock(cell);
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
        }

        _voxels.SetMany(pending);
        var packedCustomShapes = new Dictionary<bool[], ReadOnlyMemory<ulong>>();
        foreach (KeyValuePair<Cell, BlockDefinition> update in pending)
        {
            Cell cell = update.Key;
            _collisionOccupancy.SetOccupied(cell);
            if (update.Value.CustomShapeVoxels is { Length: 4096 } customShape)
            {
                if (!packedCustomShapes.TryGetValue(customShape, out ReadOnlyMemory<ulong> packedShape))
                {
                    packedShape = _customShapeCollision.CreateSnapshot(customShape);
                    packedCustomShapes.Add(customShape, packedShape);
                }
                _customShapeCollision.SetPacked(cell, packedShape);
            }
            else
            {
                _customShapeCollision.Remove(cell);
            }
            RenderChunkKey key = GetRenderChunkKey(cell);
            bool chunkWasPresent = _cellsByChunk.ContainsKey(key) || _smallCellsByChunk.ContainsKey(key);
            AddCellToChunkIndex(key, cell);
            if (!chunkWasPresent)
            {
                _chunkManifestRevision++;
                _chunkBuildQueueDirty = true;
            }
        }

        _voxelRevision++;
        _lastPreviewSignature = null;
        return pending.Keys.ToList();
    }

    private List<Cell> RemoveVoxelsBatch(IEnumerable<Cell> cellsToRemove)
    {
        Cell[] changed = cellsToRemove.Distinct().Where(_voxels.ContainsKey).ToArray();
        if (changed.Length == 0) return new List<Cell>();

        _voxels.RemoveMany(changed);
        foreach (Cell cell in changed)
        {
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
            _collisionOccupancy.ClearOccupied(cell);
            _customShapeCollision.Remove(cell);
            RenderChunkKey key = GetRenderChunkKey(cell);
            RemoveCellFromChunkIndex(key, cell);

            if (!_cellsByChunk.ContainsKey(key) && !_smallCellsByChunk.ContainsKey(key))
            {
                _chunkManifestRevision++;
                _chunkBuildQueueDirty = true;
            }
        }

        _voxelRevision++;
        _lastPreviewSignature = null;
        return changed.ToList();
    }

    private List<Cell> SetVerticalVoxelSpan(
        int x, int z, int startY, int length, BlockDefinition block, List<Cell>? changedOutput = null)
    {
        if (length <= 0 || startY < 0 || startY >= WorldHeight || !InBounds(new Cell(x, startY, z)))
            return changedOutput ?? new List<Cell>();

        int actualLength = Math.Min(length, WorldHeight - startY);
        List<Cell> changed = changedOutput ?? new List<Cell>(actualLength);
        int firstChangedIndex = changed.Count;
        for (int y = startY; y < startY + actualLength; y++)
        {
            var cell = new Cell(x, y, z);
            if (_voxels.TryGetValue(cell, out BlockDefinition? existing) && existing.Id == block.Id)
                continue;

            changed.Add(cell);
            RemoveSmallVoxelsInBlock(cell);
        }

        if (changed.Count == firstChangedIndex) return changed;

        _voxels.SetVerticalSpan(x, z, startY, actualLength, block);
        _collisionOccupancy.SetOccupiedVerticalSpan(x, z, startY, actualLength);
        for (int i = firstChangedIndex; i < changed.Count; i++)
        {
            Cell cell = changed[i];
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
            if (block.CustomShapeVoxels is { Length: 4096 } customShape)
                _customShapeCollision.Set(cell, customShape);
            else
                _customShapeCollision.Remove(cell);
        }

        int firstChunkY = FloorDiv16(startY);
        int lastChunkY = FloorDiv16(startY + actualLength - 1);
        bool addedChunk = false;
        for (int chunkY = firstChunkY; chunkY <= lastChunkY; chunkY++)
        {
            var key = new RenderChunkKey(FloorDiv16(x), chunkY, FloorDiv16(z));
            if (!_cellsByChunk.ContainsKey(key) && !_smallCellsByChunk.ContainsKey(key))
                addedChunk = true;
        }
        RemoveColumnSpanFromChunkIndex(x, z, startY, actualLength);
        AddColumnSpanToChunkIndex(x, z, startY, actualLength);
        if (addedChunk)
        {
            _chunkManifestRevision++;
            _chunkBuildQueueDirty = true;
        }

        _voxelRevision++;
        _lastPreviewSignature = null;
        return changed;
    }

    private List<Cell> RemoveVerticalVoxelSpan(
        int x, int z, int startY, int length, List<Cell>? changedOutput = null)
    {
        if (length <= 0 || startY < 0 || startY >= WorldHeight || !InBounds(new Cell(x, startY, z)))
            return changedOutput ?? new List<Cell>();

        int actualLength = Math.Min(length, WorldHeight - startY);
        List<Cell> changed = changedOutput ?? new List<Cell>();
        int firstChangedIndex = changed.Count;
        for (int y = startY; y < startY + actualLength; y++)
        {
            var cell = new Cell(x, y, z);
            if (_voxels.ContainsKey(cell))
                changed.Add(cell);
        }

        if (changed.Count == firstChangedIndex) return changed;

        _voxels.SetVerticalSpan(x, z, startY, actualLength, null);
        _collisionOccupancy.ClearOccupiedVerticalSpan(x, z, startY, actualLength);
        for (int i = firstChangedIndex; i < changed.Count; i++)
        {
            Cell cell = changed[i];
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
            _customShapeCollision.Remove(cell);
        }

        int firstChunkY = FloorDiv16(startY);
        int lastChunkY = FloorDiv16(startY + actualLength - 1);
        var previouslyPresentChunks = new List<RenderChunkKey>();
        for (int chunkY = firstChunkY; chunkY <= lastChunkY; chunkY++)
        {
            var key = new RenderChunkKey(FloorDiv16(x), chunkY, FloorDiv16(z));
            if (_cellsByChunk.ContainsKey(key) || _smallCellsByChunk.ContainsKey(key))
                previouslyPresentChunks.Add(key);
        }
        RemoveColumnSpanFromChunkIndex(x, z, startY, actualLength);
        bool removedChunk = previouslyPresentChunks.Any(key =>
            !_cellsByChunk.ContainsKey(key) && !_smallCellsByChunk.ContainsKey(key));
        if (removedChunk)
        {
            _chunkManifestRevision++;
            _chunkBuildQueueDirty = true;
        }

        _voxelRevision++;
        _lastPreviewSignature = null;
        return changed;
    }

    private bool RemoveVoxel(Cell cell)
    {
        if (!_voxels.Remove(cell)) return false;
        if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
        _attributeSelectedBlocks.Remove(cell);
        _collisionOccupancy.ClearOccupied(cell);
        _customShapeCollision.Remove(cell);
        var key = GetRenderChunkKey(cell);
        RemoveCellFromChunkIndex(key, cell);
        if (!_cellsByChunk.ContainsKey(key) && !_smallCellsByChunk.ContainsKey(key))
        {
            _chunkManifestRevision++;
            _chunkBuildQueueDirty = true;
        }
        _voxelRevision++;
        _lastPreviewSignature = null;
        return true;
    }

    private bool SetSmallVoxel(MicroCell cell, BlockDefinition block)
    {
        if (!InMicroBounds(cell)) return false;
        ushort materialId = _materials.GetId(block);
        if (_smallVoxels.TryGetValue(cell, out ushort existing) && existing == materialId) return false;
        _smallVoxels[cell] = materialId;
        _microCollisionOccupancy.SetOccupied(new Cell(cell.X, cell.Y, cell.Z));
        var key = GetRenderChunkKey(cell);
        bool chunkWasPresent = _cellsByChunk.ContainsKey(key) || _smallCellsByChunk.ContainsKey(key);
        if (!_smallCellsByChunk.TryGetValue(key, out var cells))
            _smallCellsByChunk[key] = cells = new HashSet<MicroCell>();
        cells.Add(cell);
        if (!chunkWasPresent)
        {
            _chunkManifestRevision++;
            _chunkBuildQueueDirty = true;
        }
        _voxelRevision++;
        _lastPreviewSignature = null;
        return true;
    }

    private bool RemoveSmallVoxel(MicroCell cell)
    {
        if (!_smallVoxels.Remove(cell)) return false;
        _microCollisionOccupancy.ClearOccupied(new Cell(cell.X, cell.Y, cell.Z));
        var key = GetRenderChunkKey(cell);
        if (_smallCellsByChunk.TryGetValue(key, out var cells))
        {
            cells.Remove(cell);
            if (cells.Count == 0) _smallCellsByChunk.Remove(key);
        }
        if (!_cellsByChunk.ContainsKey(key) && !_smallCellsByChunk.ContainsKey(key))
        {
            _chunkManifestRevision++;
            _chunkBuildQueueDirty = true;
        }
        _voxelRevision++;
        _lastPreviewSignature = null;
        return true;
    }

    private bool RemoveSmallVoxelsInBlock(Cell parent)
    {
        if (_smallVoxels.Count == 0 ||
            !_smallVoxels.ContainsBlockPage(parent.X, parent.Y, parent.Z))
            return false;

        bool removed = false;
        foreach (MicroCell microCell in _smallVoxels.EnumerateBlockPage(parent.X, parent.Y, parent.Z))
            removed |= RemoveSmallVoxel(microCell);
        return removed;
    }

    private void ClearVoxelData()
    {
        _voxels.Clear();
        _collisionOccupancy.Clear();
        _microCollisionOccupancy.Clear();
        _customShapeCollision.Clear();
        _smallVoxels.Clear();
        _cellsByChunk.Clear();
        _smallCellsByChunk.Clear();
        _chunkManifestRevision++;
        _chunkBuildQueueDirty = true;
        _voxelRevision++;
        _lastPreviewSignature = null;
    }

    private void RebuildChunkIndex() => RebuildChunkIndexFromRle();

    private void RebuildWorldVisuals()
    {
        _pendingRenderCells.Clear();
        RebuildChunkIndex();
        _voxelRevision++;
        _lastPreviewSignature = null;
        foreach (var key in _chunkBuildVersions.GetKeys()) RemoveChunkVisual(key);
        _renderBackend.ClearChunks();
        _chunkMeshesKnown.Clear();
        _chunkDirtySince.Clear();
        _urgentChunkBuilds.Clear();
        _chunkManifestRevision++;
        _publishedChunkManifestRevision = -1;
        _chunkBuildQueueDirty = true;
        _chunkBuildDebounceTimer.Stop();
        UpdateStats();
        UpdateSelectionVisual();
        UpdatePreview(_lastPreviewPoint);
        UpdateChunkVisibility(true);
        OpenGlViewport?.InvalidateVisual();
    }

}
