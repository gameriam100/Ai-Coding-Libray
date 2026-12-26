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
    /// <summary>
    /// Lazily hydrates one 64³ region from the current compatibility storage.
    /// Whole blocks and microvoxels retain their native coordinate resolutions;
    /// compressed microvoxel descriptors are sampled only inside this region.
    /// </summary>
    private void PopulateHierarchicalVoxelChunk(
        VoxelResolution resolution,
        HierarchicalVoxelChunkKey key,
        HierarchicalVoxelChunk chunk)
    {
        long originX = key.WorldOriginX;
        long originY = key.WorldOriginY;
        long originZ = key.WorldOriginZ;
        int minX = checked((int)originX);
        int minY = checked((int)originY);
        int minZ = checked((int)originZ);
        int maxX = checked((int)(originX + HierarchicalVoxelChunk.Edge - 1L));
        int maxY = checked((int)(originY + HierarchicalVoxelChunk.Edge - 1L));
        int maxZ = checked((int)(originZ + HierarchicalVoxelChunk.Edge - 1L));

        if (resolution == VoxelResolution.WholeBlock)
        {
            int firstY = (int)Math.Clamp((long)minY, 0L, WorldHeight);
            int endYExclusive = (int)Math.Clamp((long)maxY + 1L, 0L, WorldHeight);
            if (endYExclusive <= firstY)
                return;

            foreach (RleVoxelSpan span in _voxels.EnumerateOccupiedSpansInRegion(
                minX, maxX, firstY, endYExclusive, minZ, maxZ))
            {
                int startY = Math.Max(firstY, span.StartY);
                int endY = (int)Math.Min((long)endYExclusive, (long)span.StartY + span.Length);
                for (int y = startY; y < endY; y++)
                    chunk.SetVoxel(span.X - minX, y - minY, span.Z - minZ, span.VoxelType);
            }
            return;
        }

        if (resolution != VoxelResolution.MicroVoxel)
            throw new ArgumentOutOfRangeException(nameof(resolution));

        var bounds = new MicroVoxelRegionBounds(minX, minY, minZ, maxX, maxY, maxZ);
        foreach (MicroVoxelRegionDescriptor descriptor in _smallVoxels.CaptureCompressedRegions(bounds))
        {
            if (!bounds.TryIntersect(descriptor.Bounds, out MicroVoxelRegionBounds clipped))
                continue;

            for (int y = clipped.MinY; ; y++)
            {
                for (int z = clipped.MinZ; ; z++)
                {
                    for (int x = clipped.MinX; ; x++)
                    {
                        if (descriptor.TryGetMaterial(x, y, z, out ushort materialId))
                            chunk.SetVoxel(x - minX, y - minY, z - minZ, materialId);
                        if (x == clipped.MaxX) break;
                    }
                    if (z == clipped.MaxZ) break;
                }
                if (y == clipped.MaxY) break;
            }
        }

        foreach (KeyValuePair<MicroCell, ushort> entry in _smallVoxels.CaptureMaterializedCells(bounds))
        {
            MicroCell cell = entry.Key;
            chunk.SetVoxel(cell.X - minX, cell.Y - minY, cell.Z - minZ, entry.Value);
        }
    }

    private void SetVoxel(Cell cell, BlockDefinition block)
    {
        if (!InBounds(cell)) return;
        ReviveBlock(block);
        // A full-size block owns the entire 16³ microcell volume. Replacing or
        // restoring a large block therefore removes any microvoxels in that cell.
        RemoveSmallVoxelsInBlock(cell);
        if (_voxels.TryGetValue(cell, out var existing) && existing.Id == block.Id) return;
        if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
        _attributeSelectedBlocks.Remove(cell);
        _hierarchicalVoxelWorld.SetVoxel(VoxelResolution.WholeBlock,
            cell.X, cell.Y, cell.Z, _materials.GetId(block),
            () => _voxels[cell] = block);
        SyncWholeBlockCollisionProjection(cell);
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
            ReviveBlock(block);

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

        _hierarchicalVoxelWorld.ApplyBatch(pending.Select(update =>
            new HierarchicalVoxelMutation(VoxelResolution.WholeBlock,
                update.Key.X, update.Key.Y, update.Key.Z, _materials.GetId(update.Value))),
            () => _voxels.SetMany(pending));
        var packedCustomShapes = new Dictionary<bool[], ReadOnlyMemory<ulong>>();
        foreach (KeyValuePair<Cell, BlockDefinition> update in pending)
        {
            Cell cell = update.Key;
            SyncWholeBlockCollisionProjection(cell, packedCustomShapes);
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

        _hierarchicalVoxelWorld.ApplyBatch(changed.Select(cell =>
            new HierarchicalVoxelMutation(VoxelResolution.WholeBlock,
                cell.X, cell.Y, cell.Z, 0)),
            () => _voxels.RemoveMany(changed));
        foreach (Cell cell in changed)
        {
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
            SyncWholeBlockCollisionProjection(cell);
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

    private void SetVerticalVoxelSpan(
        int x, int z, int startY, int length, BlockDefinition block,
        HashSet<RenderChunkKey> primaryChunks,
        HashSet<RenderChunkKey> dirtyChunks,
        HashSet<RenderChunkKey> lightSourceChunks)
    {
        if (length <= 0 || startY < 0 || startY >= WorldHeight || !InBounds(new Cell(x, startY, z)))
            return;

        ReviveBlock(block);
        int actualLength = Math.Min(length, WorldHeight - startY);
        int changedCount = 0;
        int lastChangedChunkY = int.MinValue;
        for (int y = startY; y < startY + actualLength; y++)
        {
            var cell = new Cell(x, y, z);
            if (_voxels.TryGetValue(cell, out BlockDefinition? existing) && existing.Id == block.Id)
                continue;

            changedCount++;
            RemoveSmallVoxelsInBlock(cell);
            bool lightSourceChanged = _blockAttributes.Remove(cell);
            _attributeSelectedBlocks.Remove(cell);
            RecordSelectionChunkChange(
                cell, primaryChunks, dirtyChunks, lightSourceChunks,
                lightSourceChanged, ref lastChangedChunkY);
        }

        if (changedCount == 0) return;

        ushort materialId = _materials.GetId(block);
        _hierarchicalVoxelWorld.ApplyBatch(Enumerable.Range(startY, actualLength).Select(y =>
            new HierarchicalVoxelMutation(VoxelResolution.WholeBlock, x, y, z, materialId)),
            () => _voxels.SetVerticalSpan(x, z, startY, actualLength, block));
        SyncWholeBlockVerticalSpanCollisionProjection(x, z, startY, actualLength, block);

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
    }

    private void RemoveVerticalVoxelSpan(
        int x, int z, int startY, int length,
        HashSet<RenderChunkKey> primaryChunks,
        HashSet<RenderChunkKey> dirtyChunks,
        HashSet<RenderChunkKey> lightSourceChunks,
        bool knownOccupiedSpan = false)
    {
        if (length <= 0 || startY < 0 || startY >= WorldHeight || !InBounds(new Cell(x, startY, z)))
            return;

        int actualLength = Math.Min(length, WorldHeight - startY);
        int changedCount = 0;
        int lastChangedChunkY = int.MinValue;
        for (int y = startY; y < startY + actualLength; y++)
        {
            var cell = new Cell(x, y, z);
            if (!knownOccupiedSpan && !_voxels.ContainsKey(cell))
                continue;

            changedCount++;
            bool lightSourceChanged = _blockAttributes.Remove(cell);
            _attributeSelectedBlocks.Remove(cell);
            RecordSelectionChunkChange(
                cell, primaryChunks, dirtyChunks, lightSourceChunks,
                lightSourceChanged, ref lastChangedChunkY);
        }

        if (changedCount == 0) return;

        _hierarchicalVoxelWorld.ApplyBatch(Enumerable.Range(startY, actualLength).Select(y =>
            new HierarchicalVoxelMutation(VoxelResolution.WholeBlock, x, y, z, 0)),
            () => _voxels.SetVerticalSpan(x, z, startY, actualLength, null));
        SyncWholeBlockVerticalSpanCollisionProjection(x, z, startY, actualLength, null);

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
    }

    private bool RemoveVoxel(Cell cell)
    {
        if (!_voxels.ContainsKey(cell)) return false;
        _hierarchicalVoxelWorld.SetVoxel(VoxelResolution.WholeBlock,
            cell.X, cell.Y, cell.Z, 0,
            () => _voxels.Remove(cell));
        if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
        _attributeSelectedBlocks.Remove(cell);
        SyncWholeBlockCollisionProjection(cell);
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
        ReviveBlock(block);
        ushort materialId = _materials.GetId(block);
        if (_smallVoxels.TryGetValue(cell, out ushort existing) && existing == materialId) return false;

        bool materializesCompressedPage = _smallVoxels.HasCompressedRegionIn(GetMicroPageBounds(cell));
        var key = GetRenderChunkKey(cell);
        bool chunkWasPresent = _cellsByChunk.ContainsKey(key) ||
            _smallCellsByChunk.ContainsKey(key) ||
            _smallVoxels.HasCompressedRegionIn(GetMicroRenderChunkBounds(key));
        _hierarchicalVoxelWorld.SetVoxel(VoxelResolution.MicroVoxel,
            cell.X, cell.Y, cell.Z, materialId,
            () => _smallVoxels[cell] = materialId);

        if (materializesCompressedPage)
        {
            SynchronizeMaterializedMicroPage(cell);
        }
        else
        {
            SyncMicroVoxelCollisionProjection(cell);
            if (!_smallCellsByChunk.TryGetValue(key, out var cells))
                _smallCellsByChunk[key] = cells = new HashSet<MicroCell>();
            cells.Add(cell);
        }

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
        bool materializesCompressedPage = _smallVoxels.HasCompressedRegionIn(GetMicroPageBounds(cell));
        if (!_smallVoxels.TryGetValue(cell, out _)) return false;
        _hierarchicalVoxelWorld.SetVoxel(VoxelResolution.MicroVoxel,
            cell.X, cell.Y, cell.Z, 0,
            () => _smallVoxels.Remove(cell));

        var key = GetRenderChunkKey(cell);
        if (materializesCompressedPage)
        {
            SynchronizeMaterializedMicroPage(cell);
        }
        else
        {
            SyncMicroVoxelCollisionProjection(cell);
            if (_smallCellsByChunk.TryGetValue(key, out var cells))
            {
                cells.Remove(cell);
                if (cells.Count == 0) _smallCellsByChunk.Remove(key);
            }
        }

        if (!_cellsByChunk.ContainsKey(key) && !_smallCellsByChunk.ContainsKey(key) &&
            !_smallVoxels.HasCompressedRegionIn(GetMicroRenderChunkBounds(key)))
        {
            _chunkManifestRevision++;
            _chunkBuildQueueDirty = true;
        }
        _voxelRevision++;
        _lastPreviewSignature = null;
        return true;
    }

    // Copy-on-write expands exactly one 16³ descriptor page. Promote its remaining
    // occupied cells into the live chunk index and collision bitset so a single edit
    // cannot make untouched neighbors in that page invisible or non-collidable.
    private void SynchronizeMaterializedMicroPage(MicroCell editedCell)
    {
        int pageX = FloorDiv(editedCell.X, 16);
        int pageY = FloorDiv(editedCell.Y, 16);
        int pageZ = FloorDiv(editedCell.Z, 16);
        SyncMicroVoxelCollisionProjection(editedCell);
        foreach (MicroCell cell in _smallVoxels.EnumerateBlockPage(pageX, pageY, pageZ))
        {
            SyncMicroVoxelCollisionProjection(cell);
            RenderChunkKey key = GetRenderChunkKey(cell);
            if (!_smallCellsByChunk.TryGetValue(key, out var cells))
                _smallCellsByChunk[key] = cells = new HashSet<MicroCell>();
            cells.Add(cell);
        }
    }

    /// <summary>
    /// Rebuilds the player-simulation collision bitset from the canonical
    /// hierarchical block material. The bitset remains an atomic read projection
    /// because the movement worker must not hydrate WPF-owned storage itself.
    /// </summary>
    private void SyncWholeBlockCollisionProjection(
        Cell cell,
        Dictionary<bool[], ReadOnlyMemory<ulong>>? packedShapes = null)
    {
        if (!HierarchicalVoxelCollisionProjection.Synchronize(
            _hierarchicalVoxelWorld, VoxelResolution.WholeBlock,
            cell.X, cell.Y, cell.Z, _collisionOccupancy, out ushort materialId))
        {
            _customShapeCollision.Remove(cell);
            return;
        }

        BlockDefinition block = _materials.GetBlock(materialId);
        if (block.CustomShapeVoxels is not { Length: 4096 } shape)
        {
            _customShapeCollision.Remove(cell);
            return;
        }

        if (packedShapes is not null && packedShapes.TryGetValue(shape, out ReadOnlyMemory<ulong> shared))
        {
            _customShapeCollision.SetPacked(cell, shared);
            return;
        }

        ReadOnlyMemory<ulong> packed = _customShapeCollision.CreateSnapshot(shape);
        packedShapes?.Add(shape, packed);
        _customShapeCollision.SetPacked(cell, packed);
    }

    /// <summary>
    /// Mirrors a committed hierarchical vertical-span mutation into the atomic
    /// player collision projection. The dense block mask is updated in bulk;
    /// custom-shape entries share one immutable packed snapshot across the span.
    /// </summary>
    private void SyncWholeBlockVerticalSpanCollisionProjection(
        int x, int z, int startY, int length, BlockDefinition? block)
    {
        if (length <= 0) return;

        if (block is null)
        {
            _collisionOccupancy.ClearOccupiedVerticalSpan(x, z, startY, length);
            for (int y = startY; y < startY + length; y++)
                _customShapeCollision.Remove(new Cell(x, y, z));
            return;
        }

        _collisionOccupancy.SetOccupiedVerticalSpan(x, z, startY, length);
        if (block.CustomShapeVoxels is not { Length: RayShapeData.VoxelCount } shape)
        {
            for (int y = startY; y < startY + length; y++)
                _customShapeCollision.Remove(new Cell(x, y, z));
            return;
        }

        ReadOnlyMemory<ulong> packed = _customShapeCollision.CreateSnapshot(shape);
        for (int y = startY; y < startY + length; y++)
            _customShapeCollision.SetPacked(new Cell(x, y, z), packed);
    }

    /// <summary>
    /// Rebuilds the player-simulation microvoxel collision bitset from the
    /// canonical 1/16-block material layer while retaining atomic worker reads.
    /// </summary>
    private void SyncMicroVoxelCollisionProjection(MicroCell cell)
    {
        HierarchicalVoxelCollisionProjection.Synchronize(
            _hierarchicalVoxelWorld, VoxelResolution.MicroVoxel,
            cell.X, cell.Y, cell.Z, _microCollisionOccupancy, out _);
    }

    private static void RecordSelectionChunkChange(
        Cell cell,
        HashSet<RenderChunkKey> primaryChunks,
        HashSet<RenderChunkKey> dirtyChunks,
        HashSet<RenderChunkKey> lightSourceChunks,
        bool lightSourceChanged,
        ref int lastChangedChunkY)
    {
        RenderChunkKey key = GetRenderChunkKey(cell);
        int localX = FloorMod(cell.X, RenderChunkSize);
        int localY = FloorMod(cell.Y, RenderChunkSize);
        int localZ = FloorMod(cell.Z, RenderChunkSize);

        // Selection spans are processed in ascending Y for one X/Z column.
        // Record the primary chunk and X/Z boundary neighbors once per touched
        // render-chunk section rather than once per changed voxel.
        if (key.Y != lastChangedChunkY)
        {
            primaryChunks.Add(key);
            dirtyChunks.Add(key);
            lastChangedChunkY = key.Y;

            int minDx = localX == 0 ? -1 : 0;
            int maxDx = localX == RenderChunkSize - 1 ? 1 : 0;
            int minDz = localZ == 0 ? -1 : 0;
            int maxDz = localZ == RenderChunkSize - 1 ? 1 : 0;
            AddChunkNeighbors(dirtyChunks, key, minDx, maxDx, 0, 0, minDz, maxDz);
        }

        // A changed voxel on a Y chunk face can affect neighboring face, edge,
        // and corner AO samples, including diagonal chunks at the same X/Z edge.
        if (localY == 0 || localY == RenderChunkSize - 1)
        {
            int minDx = localX == 0 ? -1 : 0;
            int maxDx = localX == RenderChunkSize - 1 ? 1 : 0;
            int minDy = localY == 0 ? -1 : 0;
            int maxDy = localY == RenderChunkSize - 1 ? 1 : 0;
            int minDz = localZ == 0 ? -1 : 0;
            int maxDz = localZ == RenderChunkSize - 1 ? 1 : 0;
            AddChunkNeighbors(dirtyChunks, key, minDx, maxDx, minDy, maxDy, minDz, maxDz);
        }

        if (lightSourceChanged)
            lightSourceChunks.Add(key);
    }

    private static void AddChunkNeighbors(
        HashSet<RenderChunkKey> dirtyChunks,
        RenderChunkKey key,
        int minDx, int maxDx,
        int minDy, int maxDy,
        int minDz, int maxDz)
    {
        for (int ox = minDx; ox <= maxDx; ox++)
        for (int oy = minDy; oy <= maxDy; oy++)
        for (int oz = minDz; oz <= maxDz; oz++)
        {
            if (ox == 0 && oy == 0 && oz == 0) continue;
            dirtyChunks.Add(key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz });
        }
    }

    private bool RemoveSmallVoxelsInBlock(Cell parent)
    {
        if (!_smallVoxels.HasAny ||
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
        GpuViewCap.Reset();
        ResetStreamingDistance();
        _renderBackend.ClearChunks();
        _chunkMeshesKnown.Clear();
        _chunkMeshesRefused.Clear();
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
