namespace VoxelForge.Native;

public partial class MainWindow
{
    private sealed record UndoRegion(Cell Min, Cell Max, ushort[] Types);
    private sealed record UndoEntry(RleVoxelWorld.Snapshot? World, UndoRegion? Region);

    private static bool InRegion(Cell c, Cell min, Cell max) =>
        c.X >= min.X && c.X <= max.X && c.Y >= min.Y && c.Y <= max.Y && c.Z >= min.Z && c.Z <= max.Z;

    private static IEnumerable<Cell> RegionCells(Cell min, Cell max)
    {
        for (int x = min.X; x <= max.X; x++)
        for (int z = min.Z; z <= max.Z; z++)
        for (int y = min.Y; y <= max.Y; y++)
            yield return new Cell(x, y, z);
    }

    private UndoRegion CaptureRegion(Cell min, Cell max) =>
        new(min, max, RegionCells(min, max).Select(_voxels.GetVoxelType).ToArray());

    private Dictionary<MicroCell, string> CaptureRegionSmall(Cell min, Cell max) =>
        _smallVoxels.Where(p => InRegion(ToBlockCell(p.Key), min, max))
            .ToDictionary(p => p.Key, p => _materials.GetBlock(p.Value).Id);

    private void WriteRegion(Cell min, Cell max, Func<Cell, (bool Write, BlockDefinition? Block)> target)
    {
        if (_smallVoxels.Count > 0)
        {
            MicroCell[] covered = _smallVoxels.Keys
                .Where(m => InRegion(ToBlockCell(m), min, max) && target(ToBlockCell(m)).Write)
                .ToArray();
            foreach (MicroCell micro in covered) RemoveSmallVoxel(micro);
        }

        for (int x = min.X; x <= max.X; x++)
        for (int z = min.Z; z <= max.Z; z++)
        {
            if (!InBounds(new Cell(x, min.Y, z))) continue;
            int y = min.Y;
            while (y <= max.Y)
            {
                var (write, block) = target(new Cell(x, y, z));
                int start = y++;
                if (!write) continue;
                while (y <= max.Y && target(new Cell(x, y, z)) is { Write: true } next && next.Block == block) y++;
                WriteRun(x, z, start, y - start, block);
            }
        }

        _chunkManifestRevision++;
        _chunkBuildQueueDirty = true;
        _voxelRevision++;
        _lastPreviewSignature = null;
    }

    private void WriteRun(int x, int z, int startY, int length, BlockDefinition? block)
    {
        ushort type = block is null ? (ushort)0 : _materials.GetId(block);
        bool changed = false;
        for (int y = startY; y < startY + length; y++)
        {
            var cell = new Cell(x, y, z);
            if (_voxels.GetVoxelType(cell) == type) continue;
            changed = true;
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
            if (block is null) _collisionOccupancy.ClearOccupied(cell);
            else _collisionOccupancy.SetOccupied(cell);
            if (block?.CustomShapeVoxels is { Length: 4096 } shape) _customShapeCollision.Set(cell, shape);
            else _customShapeCollision.Remove(cell);
        }
        if (!changed) return;
        _voxels.SetVerticalSpan(x, z, startY, length, block);
        RemoveColumnSpanFromChunkIndex(x, z, startY, length);
        if (block is not null) AddColumnSpanToChunkIndex(x, z, startY, length);
    }

    private void RefreshRegion(Cell min, Cell max)
    {
        int padding = _lightSourceCellsPendingRefresh.RemoveWhere(c => InRegion(c, min, max)) > 0 ? 1 : 0;
        var dirty = new HashSet<RenderChunkKey>();
        for (int x = FloorDiv16(min.X - 1) - padding; x <= FloorDiv16(max.X + 1) + padding; x++)
        for (int y = FloorDiv16(min.Y - 1) - padding; y <= FloorDiv16(max.Y + 1) + padding; y++)
        for (int z = FloorDiv16(min.Z - 1) - padding; z <= FloorDiv16(max.Z + 1) + padding; z++)
            if (y >= 0 && y * RenderChunkSize < WorldHeight) dirty.Add(new RenderChunkKey(x, y, z));

        CancelConnectedPreviewRequest();
        DateTime dirtyAt = DateTime.UtcNow;
        foreach (RenderChunkKey key in dirty)
        {
            _chunkBuildVersions.Advance(key);
            _chunkMeshesKnown.Remove(key);
            _renderBackend.CancelPendingChunkUpload(key.X, key.Y, key.Z);
            CancelObsoleteChunkBuild(key);
            if (HasRenderableCells(key)) _chunkDirtySince[key] = dirtyAt;
            else
            {
                _chunkDirtySince.Remove(key);
                _urgentChunkBuilds.Remove(key);
                RemoveChunkVisual(key);
            }
        }

        UpdateStats();
        if (dirty.Count <= 64) QueueEditedChunkBuilds(dirty, dirty.ToArray());
        UpdateChunkVisibility();
        OpenGlViewport?.InvalidateVisual();
    }
}
