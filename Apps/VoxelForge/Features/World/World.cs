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

internal readonly record struct BakedBlockInstance(Cell Cell, string BlockId, BakedBlockShape Shape);
internal readonly record struct RayVoxelCustomShapeSnapshot(bool[] Occupancy, byte[]? Materials, string[]? MaterialIds);
internal readonly record struct BoundaryShapeSnapshot(int Index, BakedBlockShape Shape);

public partial class MainWindow
{
    private void InitializeWorldView()
    {
        // The GLWpfControl is the only viewport renderer. Camera metadata remains
        // in WPF camera classes because raycasting and selection projection use it.
        UpdateCamera();
    }

    private void RebuildWorldGuides()
    {
        // The OpenGL renderer owns the world floor, measurement grid and build perimeter.
        // This method remains as a compatibility hook for project-load and chunk-size events.
        OpenGlViewport?.InvalidateVisual();
    }

    private static (Point3D A, Point3D B, Point3D C, Point3D D, Vector3D Normal)[] CubeFaces() =>
    [
        (new(0,1,0), new(0,1,1), new(1,1,1), new(1,1,0), new(0,1,0)),
        (new(0,0,1), new(0,0,0), new(1,0,0), new(1,0,1), new(0,-1,0)),
        (new(1,0,0), new(1,1,0), new(1,1,1), new(1,0,1), new(1,0,0)),
        (new(0,0,1), new(0,1,1), new(0,1,0), new(0,0,0), new(-1,0,0)),
        (new(0,0,1), new(1,0,1), new(1,1,1), new(0,1,1), new(0,0,1)),
        (new(1,0,0), new(0,0,0), new(0,1,0), new(1,1,0), new(0,0,-1))
    ];

    private const int MaxHorizontalBlockCoordinate = 100_000_000;
    private static RenderChunkKey GetRenderChunkKey(Cell cell) =>
        new(FloorDiv16(cell.X), FloorDiv16(cell.Y), FloorDiv16(cell.Z));

    private static RenderChunkKey GetRenderChunkKey(MicroCell cell)
    {
        int microChunkSize = RenderChunkSize * 16;
        return new(FloorDiv(cell.X, microChunkSize), FloorDiv(cell.Y, microChunkSize), FloorDiv(cell.Z, microChunkSize));
    }

    private bool InMicroBounds(MicroCell cell) =>
        Math.Abs((long)cell.X) <= (long)MaxHorizontalBlockCoordinate * 16 &&
        cell.Y >= 0 && cell.Y < WorldHeight * 16 &&
        Math.Abs((long)cell.Z) <= (long)MaxHorizontalBlockCoordinate * 16;

    private static int FloorDiv16(int value) => FloorDiv(value, 16);
    private bool HasRenderableCells(RenderChunkKey key) =>
        (_cellsByChunk.TryGetValue(key, out var blocks) && blocks.Count > 0) ||
        (_smallCellsByChunk.TryGetValue(key, out var microBlocks) && microBlocks.Count > 0);

    private RenderChunkKey[] GetRenderableChunkKeys()
    {
        var keys = new HashSet<RenderChunkKey>(_cellsByChunk.Keys);
        foreach (RenderChunkKey key in _smallCellsByChunk.Keys)
            keys.Add(key);

        var result = new RenderChunkKey[keys.Count];
        keys.CopyTo(result);
        return result;
    }

    private static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        return remainder < 0 ? quotient - 1 : quotient;
    }
    private static int FloorMod(int value, int divisor)
    {
        int remainder = value % divisor;
        return remainder < 0 ? remainder + divisor : remainder;
    }
    private static Cell ToBlockCell(MicroCell cell) => new(FloorDiv16(cell.X), FloorDiv16(cell.Y), FloorDiv16(cell.Z));

    private void AddCellToChunkIndex(RenderChunkKey key, Cell cell)
    {
        // A changed block may already be represented by a span with its old type.
        RemoveCellFromChunkIndex(key, cell);
        AddColumnSpanToChunkIndex(cell.X, cell.Z, cell.Y, 1);
    }

    private void RemoveColumnSpanFromChunkIndex(int x, int z, int startY, int length)
    {
        int endY = checked(startY + length);
        int chunkX = FloorDiv16(x);
        int chunkZ = FloorDiv16(z);
        for (int chunkY = FloorDiv16(startY); chunkY <= FloorDiv16(endY - 1); chunkY++)
        {
            var key = new RenderChunkKey(chunkX, chunkY, chunkZ);
            if (!_cellsByChunk.TryGetValue(key, out List<RleVoxelSpan>? spans)) continue;
            for (int i = spans.Count - 1; i >= 0; i--)
            {
                RleVoxelSpan span = spans[i];
                if (span.X != x || span.Z != z) continue;
                int spanEnd = checked(span.StartY + span.Length);
                if (spanEnd <= startY || span.StartY >= endY) continue;
                spans.RemoveAt(i);
                if (span.StartY < startY)
                    spans.Insert(i++, span with { Length = startY - span.StartY });
                if (spanEnd > endY)
                    spans.Insert(i, span with { StartY = endY, Length = spanEnd - endY });
            }
            if (spans.Count == 0) _cellsByChunk.Remove(key);
        }
    }

    private void AddColumnSpanToChunkIndex(int x, int z, int startY, int length)
    {
        if (length <= 0) return;
        ushort voxelType = _voxels.GetVoxelType(new Cell(x, startY, z));
        if (voxelType == 0) return;
        int endY = checked(startY + length);
        int chunkX = FloorDiv16(x);
        int chunkZ = FloorDiv16(z);
        for (int chunkY = FloorDiv16(startY); chunkY <= FloorDiv16(endY - 1); chunkY++)
        {
            int chunkMinY = chunkY * RenderChunkSize;
            int clippedStart = Math.Max(startY, chunkMinY);
            int clippedEnd = Math.Min(endY, chunkMinY + RenderChunkSize);
            if (clippedEnd <= clippedStart) continue;
            var key = new RenderChunkKey(chunkX, chunkY, chunkZ);
            if (!_cellsByChunk.TryGetValue(key, out List<RleVoxelSpan>? spans))
                _cellsByChunk[key] = spans = new List<RleVoxelSpan>();
            int low = 0, high = spans.Count;
            while (low < high)
            {
                int mid = low + ((high - low) >> 1);
                RleVoxelSpan candidate = spans[mid];
                bool before = candidate.X < x ||
                    (candidate.X == x && (candidate.Z < z ||
                    (candidate.Z == z && candidate.StartY < clippedStart)));
                if (before) low = mid + 1;
                else high = mid;
            }
            int insertAt = low;
            spans.Insert(insertAt, new RleVoxelSpan(x, z, clippedStart, clippedEnd - clippedStart, voxelType));
            if (insertAt > 0 && TryMergeChunkSpans(spans, insertAt - 1, insertAt))
                insertAt--;
            if (insertAt + 1 < spans.Count)
                TryMergeChunkSpans(spans, insertAt, insertAt + 1);
        }
    }

    private static bool TryMergeChunkSpans(List<RleVoxelSpan> spans, int leftIndex, int rightIndex)
    {
        RleVoxelSpan left = spans[leftIndex];
        RleVoxelSpan right = spans[rightIndex];
        if (left.X != right.X || left.Z != right.Z || left.VoxelType != right.VoxelType ||
            (long)left.StartY + left.Length != right.StartY)
            return false;
        spans[leftIndex] = left with { Length = checked(left.Length + right.Length) };
        spans.RemoveAt(rightIndex);
        return true;
    }

    private void RemoveCellFromChunkIndex(RenderChunkKey key, Cell cell)
    {
        if (!_cellsByChunk.TryGetValue(key, out List<RleVoxelSpan>? spans)) return;
        int low = 0, high = spans.Count;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            RleVoxelSpan candidate = spans[mid];
            bool atOrBeforeCell = candidate.X < cell.X ||
                (candidate.X == cell.X && (candidate.Z < cell.Z ||
                (candidate.Z == cell.Z && candidate.StartY <= cell.Y)));
            if (atOrBeforeCell) low = mid + 1;
            else high = mid;
        }

        int index = low - 1;
        if (index < 0) return;
        RleVoxelSpan span = spans[index];
        if (span.X != cell.X || span.Z != cell.Z ||
            cell.Y < span.StartY || cell.Y >= (long)span.StartY + span.Length)
            return;

        spans.RemoveAt(index);
        if (span.StartY < cell.Y)
            spans.Insert(index++, span with { Length = cell.Y - span.StartY });
        int afterY = cell.Y + 1;
        int spanEnd = checked(span.StartY + span.Length);
        if (afterY < spanEnd)
            spans.Insert(index, span with { StartY = afterY, Length = spanEnd - afterY });
        if (spans.Count == 0) _cellsByChunk.Remove(key);
    }

    private void RebuildChunkIndexFromRle()
    {
        _cellsByChunk.Clear();
        _smallCellsByChunk.Clear();
        _collisionOccupancy.Clear();
        _microCollisionOccupancy.Clear();
        _customShapeCollision.Clear();
        foreach (RleVoxelSpan span in _voxels.EnumerateSpans())
        {
            int firstChunkY = FloorDiv16(span.StartY);
            int lastChunkY = FloorDiv16(checked(span.StartY + span.Length - 1));
            for (int chunkY = firstChunkY; chunkY <= lastChunkY; chunkY++)
            {
                int chunkMinY = chunkY * RenderChunkSize;
                int clippedStart = Math.Max(span.StartY, chunkMinY);
                int clippedEnd = Math.Min(checked(span.StartY + span.Length), chunkMinY + RenderChunkSize);
                if (clippedEnd <= clippedStart) continue;
                var key = new RenderChunkKey(FloorDiv16(span.X), chunkY, FloorDiv16(span.Z));
                if (!_cellsByChunk.TryGetValue(key, out List<RleVoxelSpan>? chunkSpans))
                    _cellsByChunk[key] = chunkSpans = new List<RleVoxelSpan>();
                chunkSpans.Add(span with { StartY = clippedStart, Length = clippedEnd - clippedStart });
            }

            for (int y = span.StartY; y < span.StartY + span.Length; y++)
                _collisionOccupancy.SetOccupied(new Cell(span.X, y, span.Z));
        }

        foreach (KeyValuePair<Cell, BlockDefinition> pair in _voxels)
            if (pair.Value.CustomShapeVoxels is { Length: 4096 } shape)
                _customShapeCollision.Set(pair.Key, shape);

        foreach (List<RleVoxelSpan> spans in _cellsByChunk.Values)
            spans.Sort(static (left, right) =>
            {
                int x = left.X.CompareTo(right.X);
                if (x != 0) return x;
                int z = left.Z.CompareTo(right.Z);
                return z != 0 ? z : left.StartY.CompareTo(right.StartY);
            });

        foreach (var cell in _smallVoxels.Keys)
        {
            _microCollisionOccupancy.SetOccupied(new Cell(cell.X, cell.Y, cell.Z));
            var key = GetRenderChunkKey(cell);
            if (!_smallCellsByChunk.TryGetValue(key, out var cells))
                _smallCellsByChunk[key] = cells = new HashSet<MicroCell>();
            cells.Add(cell);
        }
        _chunkManifestRevision++;
        _chunkBuildQueueDirty = true;
    }

    private static MicroCell OffsetMicroCell(MicroCell cell, Vector3D normal) => new(
        cell.X + (int)Math.Round(normal.X),
        cell.Y + (int)Math.Round(normal.Y),
        cell.Z + (int)Math.Round(normal.Z));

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
        foreach (KeyValuePair<Cell, BlockDefinition> update in pending)
        {
            Cell cell = update.Key;
            _collisionOccupancy.SetOccupied(cell);
            if (update.Value.CustomShapeVoxels is { Length: 4096 } customShape)
                _customShapeCollision.Set(cell, customShape);
            else
                _customShapeCollision.Remove(cell);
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

    private List<Cell> SetVerticalVoxelSpan(int x, int z, int startY, int length, BlockDefinition block)
    {
        if (length <= 0 || startY < 0 || startY >= WorldHeight || !InBounds(new Cell(x, startY, z)))
            return new List<Cell>();

        int actualLength = Math.Min(length, WorldHeight - startY);
        var changed = new List<Cell>(actualLength);
        for (int y = startY; y < startY + actualLength; y++)
        {
            var cell = new Cell(x, y, z);
            if (_voxels.TryGetValue(cell, out BlockDefinition? existing) && existing.Id == block.Id)
                continue;

            changed.Add(cell);
            RemoveSmallVoxelsInBlock(cell);
        }

        if (changed.Count == 0) return changed;

        _voxels.SetVerticalSpan(x, z, startY, actualLength, block);
        foreach (Cell cell in changed)
        {
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
            _collisionOccupancy.SetOccupied(cell);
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

    private List<Cell> RemoveVerticalVoxelSpan(int x, int z, int startY, int length)
    {
        if (length <= 0 || startY < 0 || startY >= WorldHeight || !InBounds(new Cell(x, startY, z)))
            return new List<Cell>();

        int actualLength = Math.Min(length, WorldHeight - startY);
        var changed = new List<Cell>();
        for (int y = startY; y < startY + actualLength; y++)
        {
            var cell = new Cell(x, y, z);
            if (_voxels.ContainsKey(cell))
                changed.Add(cell);
        }

        if (changed.Count == 0) return changed;

        _voxels.SetVerticalSpan(x, z, startY, actualLength, null);
        foreach (Cell cell in changed)
        {
            if (_blockAttributes.Remove(cell)) _lightSourceCellsPendingRefresh.Add(cell);
            _attributeSelectedBlocks.Remove(cell);
            _collisionOccupancy.ClearOccupied(cell);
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
        // A full block owns exactly one 16³ microvoxel volume. Probe only those
        // coordinates instead of scanning every microvoxel in the render chunk.
        int originX = checked(parent.X * 16);
        int originY = checked(parent.Y * 16);
        int originZ = checked(parent.Z * 16);
        bool removed = false;
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
        for (int x = 0; x < 16; x++)
            removed |= RemoveSmallVoxel(new MicroCell(originX + x, originY + y, originZ + z));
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

    private void RefreshChunksForCells(IEnumerable<Cell> changedCells, bool immediateBuild = true, int chunkPadding = 0)
    {
        var changed = changedCells.Distinct().ToArray();
        if (changed.Length == 0) return;
        if (changed.Any(cell => _lightSourceCellsPendingRefresh.Remove(cell)))
            chunkPadding = Math.Max(chunkPadding, 1);

        var primaryChunks = changed.Select(GetRenderChunkKey).Distinct().ToArray();
        var dirty = new HashSet<RenderChunkKey>();
        foreach (var cell in changed)
        {
            var key = GetRenderChunkKey(cell);
            dirty.Add(key);
            int padding = Math.Clamp(chunkPadding, 0, 2);
            for (int ox = -padding; ox <= padding; ox++)
            for (int oy = -padding; oy <= padding; oy++)
            for (int oz = -padding; oz <= padding; oz++)
                if (ox != 0 || oy != 0 || oz != 0)
                    dirty.Add(key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz });
            int lx = FloorMod(cell.X, RenderChunkSize);
            int ly = FloorMod(cell.Y, RenderChunkSize);
            int lz = FloorMod(cell.Z, RenderChunkSize);
            int minDx = lx == 0 ? -1 : 0, maxDx = lx == RenderChunkSize - 1 ? 1 : 0;
            int minDy = ly == 0 ? -1 : 0, maxDy = ly == RenderChunkSize - 1 ? 1 : 0;
            int minDz = lz == 0 ? -1 : 0, maxDz = lz == RenderChunkSize - 1 ? 1 : 0;
            // Corner ambient occlusion can cross chunk edges diagonally. Rebuild only
            // the neighboring chunks whose face/edge/corner actually touches this cell.
            for (int ox = minDx; ox <= maxDx; ox++)
            for (int oy = minDy; oy <= maxDy; oy++)
            for (int oz = minDz; oz <= maxDz; oz++)
                if (ox != 0 || oy != 0 || oz != 0)
                    dirty.Add(key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz });
        }
        dirty.RemoveWhere(key => key.Y < 0 || key.Y * RenderChunkSize >= WorldHeight);
        if (dirty.Count == 0) return;

        _voxelRevision++;
        _lastPreviewSignature = null;
        DateTime dirtyAt = DateTime.UtcNow;
        foreach (var key in dirty)
        {
            // Invalidate stale CPU results and cancel work that can no longer be
            // published. Debouncing/coalescing keeps rapid edit strokes to the newest
            // snapshot instead of allowing obsolete meshes to consume CPU.
            _chunkBuildVersions.Advance(key);
            _chunkMeshesKnown.Remove(key);
            _renderBackend.CancelPendingChunkUpload(key.X, key.Y, key.Z);
            CancelObsoleteChunkBuild(key);

            if (HasRenderableCells(key))
                _chunkDirtySince[key] = dirtyAt;
            else
            {
                _chunkDirtySince.Remove(key);
                _urgentChunkBuilds.Remove(key);
                RemoveChunkVisual(key);
            }
        }

        _chunkBuildQueueDirty = true;
        UpdateStats();
        // Avoid rebuilding brush previews during first-person movement/edit strokes.
        if (!_isInteractive) UpdatePreview(_lastPreviewPoint);

        if (immediateBuild)
        {
            QueueEditedChunkBuilds(dirty, primaryChunks);
            // This publishes the chunk list only if an occupied chunk was added/removed.
            UpdateChunkVisibility();
        }
        else
        {
            UpdateChunkVisibility();
            _chunkBuildDebounceTimer.Stop();
            _chunkBuildDebounceTimer.Start();
        }
        OpenGlViewport?.InvalidateVisual();
    }

    private void RefreshChunksForMicroCells(IEnumerable<MicroCell> changedCells, bool immediateBuild = true)
    {
        const int microChunkSize = RenderChunkSize * 16;
        var changed = changedCells.Distinct().ToArray();
        var primaryChunks = changed.Select(GetRenderChunkKey).Distinct().ToArray();
        var dirty = new HashSet<RenderChunkKey>();
        foreach (var cell in changed)
        {
            var key = GetRenderChunkKey(cell);
            dirty.Add(key);
            int lx = FloorMod(cell.X, microChunkSize);
            int ly = FloorMod(cell.Y, microChunkSize);
            int lz = FloorMod(cell.Z, microChunkSize);
            int minDx = lx == 0 ? -1 : 0, maxDx = lx == microChunkSize - 1 ? 1 : 0;
            int minDy = ly == 0 ? -1 : 0, maxDy = ly == microChunkSize - 1 ? 1 : 0;
            int minDz = lz == 0 ? -1 : 0, maxDz = lz == microChunkSize - 1 ? 1 : 0;
            for (int ox = minDx; ox <= maxDx; ox++)
            for (int oy = minDy; oy <= maxDy; oy++)
            for (int oz = minDz; oz <= maxDz; oz++)
            {
                var neighbor = key with { X = key.X + ox, Y = key.Y + oy, Z = key.Z + oz };
                if (neighbor.Y < 0 || neighbor.Y * RenderChunkSize >= WorldHeight) continue;
                dirty.Add(neighbor);
            }
        }
        if (dirty.Count == 0) return;
        _voxelRevision++;
        _lastPreviewSignature = null;
        DateTime dirtyAt = DateTime.UtcNow;
        foreach (var key in dirty)
        {
            // Preserve the previous mesh until the updated microblock mesh is ready.
            // Only chunks that have become empty are removed immediately.
            _chunkBuildVersions.Advance(key);
            _chunkMeshesKnown.Remove(key);
            // Coalesce rapid micro-block edits and cancel a superseded worker.
            CancelObsoleteChunkBuild(key);
            if (HasRenderableCells(key))
            {
                _chunkDirtySince[key] = dirtyAt;
            }
            else
            {
                _chunkDirtySince.Remove(key);
                RemoveChunkVisual(key);
            }
        }
        _chunkBuildQueueDirty = true;
        UpdateStats();
        UpdatePreview(_lastPreviewPoint);
        if (immediateBuild)
        {
            QueueEditedChunkBuilds(dirty, primaryChunks);
            // The chunk manifest already records occupancy changes. A forced update
            // would also trigger a full world-wide priority re-sort for ordinary edits.
            UpdateChunkVisibility();
            if (!_chunkBuildDebounceTimer.IsEnabled) _chunkBuildDebounceTimer.Start();
        }
        else
        {
            UpdateChunkVisibility();
            _chunkBuildDebounceTimer.Stop();
            _chunkBuildDebounceTimer.Start();
        }
    }

    private Point3D GetBuildPriorityCameraPosition()
    {
        if (_isInteractive) return _cameraEye;
        // Orbiting changes the camera position without changing the viewed region.
        // Keep chunk streaming and build priority anchored to the stable world focus.
        return _focus;
    }

    private void QueueEditedChunkBuilds(HashSet<RenderChunkKey> dirty, RenderChunkKey[] primaryChunks)
    {
        if (dirty.Count == 0) return;
        Point3D camera = GetBuildPriorityCameraPosition();
        double DistanceSquared(RenderChunkKey key)
        {
            double dx = key.X * RenderChunkSize + RenderChunkSize * 0.5 - camera.X;
            double dy = key.Y * RenderChunkSize + RenderChunkSize * 0.5 - camera.Y;
            double dz = key.Z * RenderChunkSize + RenderChunkSize * 0.5 - camera.Z;
            return dx * dx + dy * dy + dz * dz;
        }

        // The chunk containing the actual edit is built first; boundary-neighbor
        // chunks follow in camera-distance order so the changed block appears first.
        var primary = primaryChunks.Where(dirty.Contains).Distinct().ToArray();
        var ordered = primary
            .Concat(dirty.Except(primary)
                .OrderBy(DistanceSquared)
                .ThenBy(key => key.Y)
                .ThenBy(key => key.Z)
                .ThenBy(key => key.X))
            .Distinct()
            .ToArray();
        foreach (var key in ordered) QueueChunkBuild(key, bypassDebounce: true);
    }

    private void RemoveChunkVisual(RenderChunkKey key, bool invalidateViewport = true)
    {
        _chunkDirtySince.Remove(key);
        _chunkBuildVersions.Advance(key);
        _chunkMeshesKnown.Remove(key);
        if (_chunkBuildCancellations.Remove(key, out var pending))
        {
            try { pending.Cancel(); } catch (ObjectDisposedException) { }
        }
        _renderBackend.RemoveChunk(key.X, key.Y, key.Z);
        if (invalidateViewport) OpenGlViewport?.InvalidateVisual();
    }

    private void CancelObsoleteChunkBuild(RenderChunkKey key)
    {
        if (!_chunkBuildCancellations.TryGetValue(key, out var cancellation)) return;
        _urgentChunkBuilds.Add(key);
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void QueueChunkBuild(RenderChunkKey key, bool bypassDebounce = false)
    {
        if (!_renderChunksEnabled) return;
        bool urgent = bypassDebounce || _urgentChunkBuilds.Remove(key);
        bool hasBlocks = _cellsByChunk.TryGetValue(key, out var indexedCells) && indexedCells.Count > 0;
        bool hasMicroBlocks = _smallCellsByChunk.TryGetValue(key, out var indexedMicroCells) && indexedMicroCells.Count > 0;
        if (!hasBlocks && !hasMicroBlocks)
        {
            _urgentChunkBuilds.Remove(key);
            _chunkDirtySince.Remove(key);
            RemoveChunkVisual(key);
            return;
        }
        if (!_openGlAvailable) return;
        EnsureWorkerSchedulerSampling();
        if (_chunkBuildCancellations.ContainsKey(key))
        {
            if (urgent) _urgentChunkBuilds.Add(key);
            return;
        }
        // A known chunk is either already resident or already admitted to the
        // build pipeline. Do not snapshot and mesh it again until an edit or
        // eviction explicitly invalidates its known state.
        if (_chunkMeshesKnown.Contains(key)) return;

        int activeBuilds = Volatile.Read(ref _activeChunkBuildJobs);
        int outstandingLoads = Math.Max(_chunkBuildCancellations.Count, activeBuilds) + _renderBackend.PendingChunkUploadCount;
        if (outstandingLoads >= MemoryBudget.MaxLoadsInFlight || activeBuilds >= WorkerSlotLimit)
        {
            if (urgent) _urgentChunkBuilds.Add(key);
            return;
        }
        if (!urgent && _chunkDirtySince.TryGetValue(key, out var dirtyAt) &&
            (DateTime.UtcNow - dirtyAt).TotalMilliseconds < 120.0) return;

        _chunkMeshesKnown.Add(key);
        Interlocked.Increment(ref _activeChunkBuildJobs);

        // Build generation is advanced when a job starts and invalidated immediately
        // by every subsequent edit. A stale worker can never publish over a new mesh.
        long version = _chunkBuildVersions.Advance(key);
        long snapshotPreparationStart = System.Diagnostics.Stopwatch.GetTimestamp();
        int indexedCellCount = hasBlocks
            ? indexedCells!.Sum(span => span.Length)
            : 0;
        var cells = new BlockCellSnapshot[indexedCellCount];
        var bakedBlocks = new List<BakedBlockInstance>();
        var rayCustomShapes = new Dictionary<string, RayVoxelCustomShapeSnapshot>(StringComparer.Ordinal);
        // Resolve each custom block definition once for this chunk snapshot. The
        // global baked-shape cache validates 4,096 occupancy values and material
        // inputs, so repeating that lookup for every placed instance stalls capture.
        var bakedShapeLookup = new BakedBlockShapeLookup();
        int cellCount = 0;
        if (hasBlocks)
        {
            foreach (RleVoxelSpan span in indexedCells!)
            for (int y = span.StartY; y < span.StartY + span.Length; y++)
            {
                var cell = new Cell(span.X, y, span.Z);
                if (!_voxels.TryGetValue(cell, out BlockDefinition? block)) continue;
                if (block.CustomShapeVoxels is { Length: RayVoxelShape.VoxelCount } shape)
                {
                    if (!rayCustomShapes.ContainsKey(block.Id))
                        rayCustomShapes.Add(block.Id, new RayVoxelCustomShapeSnapshot(
                            (bool[])shape.Clone(),
                            block.CustomShapeMaterials is { Length: RayVoxelShape.VoxelCount } materials ? (byte[])materials.Clone() : null,
                            block.CustomShapeColorIds is { Length: > 0 } colorIds ? (string[])colorIds.Clone() : null));
                    if (bakedShapeLookup.GetOrBake(block.Id, shape, block.CustomShapeMaterials, block.CustomShapeColorIds) is { IsFullCube: false } baked)
                    {
                        bakedBlocks.Add(new BakedBlockInstance(cell, block.Id, baked));
                        continue;
                    }
                }
                cells[cellCount++] = new BlockCellSnapshot(cell, block.Id);
            }
        }
        if (cellCount != cells.Length) Array.Resize(ref cells, cellCount);

        var smallCells = new SmallBlockSnapshot[hasMicroBlocks ? indexedMicroCells!.Count : 0];
        int smallCellCount = 0;
        if (hasMicroBlocks)
        {
            foreach (var cell in indexedMicroCells!)
                if (_smallVoxels.TryGetValue(cell, out ushort materialId))
                    smallCells[smallCellCount++] = new SmallBlockSnapshot(cell, _materials.GetBlock(materialId).Id);
        }
        if (smallCellCount != smallCells.Length) Array.Resize(ref smallCells, smallCellCount);
        int inputCellCount = cells.Length + smallCells.Length + bakedBlocks.Count;


        int originX = key.X * RenderChunkSize;
        int originY = key.Y * RenderChunkSize;
        int originZ = key.Z * RenderChunkSize;

        bool useSunlightShading = _blockSunlightShadingEnabled && cellCount > 0;
        SkylightHeightSnapshot skylight = default;
        if (useSunlightShading)
        {
            // Cache an 18x18 surface-height halo. The worker uses it to seed open-air
            // light, then propagates that light through connected cave openings.
            int sunlightSizeX = RenderChunkSize + 2;
            int sunlightSizeZ = RenderChunkSize + 2;
            var surfaceHeights = new int[sunlightSizeX * sunlightSizeZ];
            for (int localZ = 0; localZ < sunlightSizeZ; localZ++)
            for (int localX = 0; localX < sunlightSizeX; localX++)
            {
                surfaceHeights[localX + sunlightSizeX * localZ] =
                    _voxels.GetSurfaceHeight(originX + localX - 1, originZ + localZ - 1, WorldHeight);
            }
            skylight = new SkylightHeightSnapshot(
                surfaceHeights, originX - 1, originZ - 1, sunlightSizeX, sunlightSizeZ);
        }

        int minX = originX - 1, minY = Math.Max(0, originY - 1), minZ = originZ - 1;
        int maxX = originX + RenderChunkSize;
        int maxY = Math.Min(WorldHeight - 1, originY + RenderChunkSize);
        int maxZ = originZ + RenderChunkSize;

        // Capture only immutable column transitions on the UI thread. Expanding
        // those transitions into 5,832 occupancy cells now happens on the worker.
        var occupancyColumns = new ChunkOccupancyColumnSnapshot[(RenderChunkSize + 2) * (RenderChunkSize + 2)];
        int occupancyColumnIndex = 0;
        for (int x = minX; x <= maxX; x++)
        for (int z = minZ; z <= maxZ; z++)
        {
            RleSurfaceTransition[] transitions = _voxels.GetColumnTransitions(x, z, minY, maxY + 1).ToArray();
            bool fallbackOccupied = transitions.Length == 0 && _voxels.ContainsKey(new Cell(x, minY, z));
            occupancyColumns[occupancyColumnIndex++] = new ChunkOccupancyColumnSnapshot(
                x - originX + 1, z - originZ + 1, fallbackOccupied, transitions);
        }

        // Capture neighboring custom-shape references without retaining access to
        // the live voxel dictionary in the mesh worker.
        var boundaryShapes = new List<BoundaryShapeSnapshot>();
        if (bakedBlocks.Count > 0)
        {
            for (int z = 0; z < 18; z++)
            for (int y = 0; y < 18; y++)
            for (int x = 0; x < 18; x++)
            {
                if (x is > 0 and < 17 && y is > 0 and < 17 && z is > 0 and < 17) continue;
                if (!_voxels.TryGetValue(new Cell(originX + x - 1, originY + y - 1, originZ + z - 1), out var block) ||
                    block.CustomShapeVoxels is not { Length: 4096 } shape) continue;
                BakedBlockShape baked = bakedShapeLookup.GetOrBake(
                    block.Id, shape, block.CustomShapeMaterials, block.CustomShapeColorIds);
                if (!baked.IsFullCube)
                    boundaryShapes.Add(new BoundaryShapeSnapshot(x + 18 * (y + 18 * z), baked));
            }
        }

        // Snapshot neighboring microvoxel coordinates; HashSet construction and
        // block occupancy extraction are deferred to the worker.
        MicroCell[] microOccupancyCells = Array.Empty<MicroCell>();
        if (smallCellCount > 0)
        {
            var neighboringMicroCells = new List<MicroCell>(smallCellCount + 4096);
            int microOriginX = originX * 16;
            int microOriginY = originY * 16;
            int microOriginZ = originZ * 16;
            for (int chunkX = key.X - 1; chunkX <= key.X + 1; chunkX++)
            for (int chunkY = key.Y - 1; chunkY <= key.Y + 1; chunkY++)
            for (int chunkZ = key.Z - 1; chunkZ <= key.Z + 1; chunkZ++)
            {
                if (!_smallCellsByChunk.TryGetValue(new RenderChunkKey(chunkX, chunkY, chunkZ), out var neighboringCells))
                    continue;
                foreach (var cell in neighboringCells)
                {
                    if (cell.X < microOriginX - 1 || cell.X > microOriginX + RenderChunkSize * 16 ||
                        cell.Y < microOriginY - 1 || cell.Y > microOriginY + RenderChunkSize * 16 ||
                        cell.Z < microOriginZ - 1 || cell.Z > microOriginZ + RenderChunkSize * 16)
                        continue;
                    neighboringMicroCells.Add(cell);
                }
            }
            microOccupancyCells = neighboringMicroCells.ToArray();
        }

        var buildCancellation = CancellationTokenSource.CreateLinkedTokenSource(_renderShutdown.Token);
        _chunkBuildCancellations[key] = buildCancellation;
        var token = buildCancellation.Token;
        bool useGreedyMeshing = _greedyMeshingEnabled;
        bool cullHiddenBlockFaces = _blockFaceCullingEnabled;
        bool useAmbientOcclusion = _blockAmbientOcclusionEnabled;
        BlockLightSource[] lightSources = CaptureBlockLightSourcesForChunk(key);
        // Worker jobs must never read the live UI-owned material lookup while the
        // editor can rebuild it after a texture/resource change.
        var layerBasesSnapshot = new Dictionary<string, int>(_blockLayerBases, StringComparer.OrdinalIgnoreCase);
        _performancePhases.RecordRenderSnapshotPreparation(
            (System.Diagnostics.Stopwatch.GetTimestamp() - snapshotPreparationStart) *
            1000.0 / System.Diagnostics.Stopwatch.Frequency);
        _ = Task.Run(async () =>
        {
            long queueStart = System.Diagnostics.Stopwatch.GetTimestamp();
            await _meshBuildGate.WaitAsync(token).ConfigureAwait(false);
            double queueWaitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - queueStart) *
                1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _performancePhases.RecordChunkMeshQueueWait(queueWaitMs);
            int concurrencyLevel = _cpuWorkerScheduler.WorkerStarted();
            try
            {
                token.ThrowIfCancellationRequested();
                long meshBuildStart = System.Diagnostics.Stopwatch.GetTimestamp();
                long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                bool buildCompleted = false;
                try
                {
                    int regionOffsetX = PackedVoxelVertexBuilder.GetRegionLocalOffset(key.X);
                    int regionOffsetY = PackedVoxelVertexBuilder.GetRegionLocalOffset(key.Y);
                    int regionOffsetZ = PackedVoxelVertexBuilder.GetRegionLocalOffset(key.Z);
                    byte[] occupancy = ChunkOccupancySnapshotBuilder.Build(originY, minY, maxY, occupancyColumns, token);

                    BakedBlockShape?[]? shapeAt = null;
                    if (bakedBlocks.Count > 0)
                    {
                        shapeAt = new BakedBlockShape?[18 * 18 * 18];
                        foreach (BakedBlockInstance instance in bakedBlocks)
                        {
                            int index = instance.Cell.X - originX + 1 +
                                18 * (instance.Cell.Y - originY + 1 + 18 * (instance.Cell.Z - originZ + 1));
                            shapeAt[index] = instance.Shape;
                            occupancy[index] = 0;
                        }
                        foreach (BoundaryShapeSnapshot boundary in boundaryShapes)
                        {
                            if (occupancy[boundary.Index] == 0) continue;
                            shapeAt[boundary.Index] = boundary.Shape;
                            occupancy[boundary.Index] = 0;
                        }
                    }

                    HashSet<MicroCell>? microOccupancy = null;
                    HashSet<Cell>? blockOccupancy = null;
                    if (smallCells.Length > 0)
                    {
                        microOccupancy = new HashSet<MicroCell>(microOccupancyCells.Length);
                        microOccupancy.UnionWith(microOccupancyCells);
                        blockOccupancy = new HashSet<Cell>();
                        for (int z = 0; z < 18; z++)
                        for (int y = 0; y < 18; y++)
                        for (int x = 0; x < 18; x++)
                            if (occupancy[x + 18 * (y + 18 * z)] != 0)
                                blockOccupancy.Add(new Cell(originX + x - 1, originY + y - 1, originZ + z - 1));
                    }

                    var packedVertices = new List<PackedVoxelVertex>(Math.Max(64, cells.Length + smallCells.Length));
                    byte[] ambientLightLevels = useSunlightShading
                        ? BuildAmbientLightMap(occupancy, skylight, originY, token)
                        : Enumerable.Repeat((byte)7, 18 * 18 * 18).ToArray();
                    RayVoxelChunkData rayVoxelData = BuildRayVoxelChunkData(
                        key, cells, bakedBlocks, smallCells, rayCustomShapes, layerBasesSnapshot,
                        ambientLightLevels, lightSources, token);
                    if (cells.Length > 0)
                        BuildGreedyChunkVertices(key, cells, occupancy, ambientLightLevels, lightSources, layerBasesSnapshot,
                            useGreedyMeshing, cullHiddenBlockFaces, useAmbientOcclusion, useSunlightShading,
                            regionOffsetX, regionOffsetY, regionOffsetZ, packedVertices, token);
                    int baseBlockQuadCount = packedVertices.Count / 4;
                    var bakedDetailVertices = new List<PackedVoxelVertex>();
                    if (bakedBlocks.Count > 0)
                        baseBlockQuadCount = BuildBakedBlockVertices(key, bakedBlocks, occupancy, shapeAt!,
                            layerBasesSnapshot, cullHiddenBlockFaces,
                            regionOffsetX, regionOffsetY, regionOffsetZ,
                            packedVertices, bakedDetailVertices, token);
                    if (smallCells.Length > 0)
                        BuildSmallBlockChunkVertices(key, smallCells, microOccupancy!, blockOccupancy!,
                            layerBasesSnapshot, regionOffsetX, regionOffsetY, regionOffsetZ, packedVertices, token);
                    if (bakedDetailVertices.Count > 0 &&
                        (long)packedVertices.Count + bakedDetailVertices.Count <=
                            (long)IndexedChunkMeshBuilder.MaxQuadsPerChunk * 4)
                        packedVertices.AddRange(bakedDetailVertices);
                    IndexedChunkMesh indexedMesh = IndexedChunkMeshBuilder.BuildPacked(
                        packedVertices, baseBlockQuadCount, token) with { RayVoxelData = rayVoxelData };
                    buildCompleted = true;
                    return indexedMesh;
                }
                finally
                {
                    double meshBuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - meshBuildStart) *
                        1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    long allocatedBytes = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocationStart);
                    if (buildCompleted)
                    {
                        _performancePhases.RecordChunkMeshBuild(meshBuildMs, allocatedBytes, inputCellCount, _cpuWorkerScheduler.ActiveWorkers);
                        _cpuWorkerScheduler.RecordBuild(concurrencyLevel, meshBuildMs, allocatedBytes, inputCellCount);
                    }
                }
            }
            finally
            {
                _cpuWorkerScheduler.WorkerFinished();
                _meshBuildGate.Release();
            }
        }, token).ContinueWith(task =>
        {
            string? error = task.IsFaulted ? task.Exception?.GetBaseException().Message : null;
            if (task.IsCanceled) _cpuWorkerScheduler.RecordCancelled();
            else if (task.IsFaulted) _cpuWorkerScheduler.RecordFailed();
            buildCancellation.Dispose();
            Interlocked.Decrement(ref _activeChunkBuildJobs);
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_chunkBuildCancellations.TryGetValue(key, out var current) &&
                        ReferenceEquals(current, buildCancellation))
                        _chunkBuildCancellations.Remove(key);

                    if (task.IsCompletedSuccessfully)
                        ApplyChunkBuildResult(key, version, task.Result);
                    else if (task.IsCanceled && _chunkBuildVersions.IsCurrent(key, version))
                    {
                        // A cancelled job that still owns the current generation did
                        // not publish a mesh. Release its known marker so streaming can retry.
                        _chunkMeshesKnown.Remove(key);
                        _urgentChunkBuilds.Add(key);
                    }
                    else if (task.IsFaulted && _chunkBuildVersions.IsCurrent(key, version))
                    {
                        _chunkMeshesKnown.Remove(key);
                        ShowStatus($"Chunk render failed: {error ?? "Unknown mesh error."}");
                    }

                    DrainUrgentChunkBuilds();
                    _chunkBuildQueueDirty = true;
                    ScheduleChunkStreaming();
                }));
            }
            catch (InvalidOperationException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void DrainUrgentChunkBuilds()
    {
        if (!_renderChunksEnabled || _urgentChunkBuilds.Count == 0 || !_openGlAvailable) return;
        Point3D camera = GetBuildPriorityCameraPosition();
        int cameraChunkX = (int)Math.Floor(camera.X / RenderChunkSize);
        int cameraChunkY = (int)Math.Floor(camera.Y / RenderChunkSize);
        int cameraChunkZ = (int)Math.Floor(camera.Z / RenderChunkSize);
        int horizontalRadiusChunks = HorizontalRenderDistanceChunks;
        int verticalRadiusChunks = VerticalRenderDistanceChunks;
        foreach (var key in _urgentChunkBuilds
            .Where(key => IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                horizontalRadiusChunks, verticalRadiusChunks))
            .OrderBy(key =>
            {
                double dx = key.X * RenderChunkSize + RenderChunkSize * 0.5 - camera.X;
                double dy = key.Y * RenderChunkSize + RenderChunkSize * 0.5 - camera.Y;
                double dz = key.Z * RenderChunkSize + RenderChunkSize * 0.5 - camera.Z;
                return dx * dx + dy * dy + dz * dz;
            })
            .ThenBy(key => key.Y)
            .ThenBy(key => key.Z)
            .ThenBy(key => key.X)
            .ToArray())
        {
            int active = Volatile.Read(ref _activeChunkBuildJobs);
            int outstanding = Math.Max(_chunkBuildCancellations.Count, active) + _renderBackend.PendingChunkUploadCount;
            if (active >= WorkerSlotLimit || outstanding >= MemoryBudget.MaxLoadsInFlight) break;
            QueueChunkBuild(key, bypassDebounce: true);
        }
        if (_urgentChunkBuilds.Count > 0) ScheduleChunkStreaming();
    }


    private static RayVoxelChunkData BuildRayVoxelChunkData(
        RenderChunkKey key,
        BlockCellSnapshot[] cells,
        List<BakedBlockInstance> bakedBlocks,
        SmallBlockSnapshot[] smallCells,
        IReadOnlyDictionary<string, RayVoxelCustomShapeSnapshot> customShapes,
        IReadOnlyDictionary<string, int> layerBases,
        byte[] ambientLightLevels,
        BlockLightSource[] lightSources,
        CancellationToken token)
    {
        if (cells.Length == 0 && bakedBlocks.Count == 0 && smallCells.Length == 0)
            return RayVoxelChunkData.Empty;

        const int lightWidth = 18;
        const int microChunkSize = RenderChunkSize * 16;
        var builder = new RayVoxelChunkDataBuilder();
        var cube = new bool[RayVoxelShape.VoxelCount];
        Array.Fill(cube, true);
        int originX = key.X * RenderChunkSize;
        int originY = key.Y * RenderChunkSize;
        int originZ = key.Z * RenderChunkSize;
        int microOriginX = key.X * microChunkSize;
        int microOriginY = key.Y * microChunkSize;
        int microOriginZ = key.Z * microChunkSize;

        foreach (BlockCellSnapshot entry in cells)
        {
            token.ThrowIfCancellationRequested();
            Cell cell = entry.Cell;
            int x = cell.X - originX;
            int y = cell.Y - originY;
            int z = cell.Z - originZ;
            if (customShapes.TryGetValue(entry.BlockId, out RayVoxelCustomShapeSnapshot custom) &&
                custom.Occupancy is { Length: RayVoxelShape.VoxelCount })
            {
                AddCustomBlock(entry.BlockId, x, y, z, cell, custom);
            }
            else
            {
                AddFullBlock(entry.BlockId, x, y, z, cell);
            }
        }

        foreach (BakedBlockInstance instance in bakedBlocks)
        {
            token.ThrowIfCancellationRequested();
            int x = instance.Cell.X - originX;
            int y = instance.Cell.Y - originY;
            int z = instance.Cell.Z - originZ;
            if (customShapes.TryGetValue(instance.BlockId, out RayVoxelCustomShapeSnapshot custom) &&
                custom.Occupancy is { Length: RayVoxelShape.VoxelCount })
                AddCustomBlock(instance.BlockId, x, y, z, instance.Cell, custom);
            else
                AddFullBlock(instance.BlockId, x, y, z, instance.Cell);
        }

        foreach (SmallBlockSnapshot entry in smallCells)
        {
            token.ThrowIfCancellationRequested();
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase))
                continue;

            int x = entry.Cell.X - microOriginX;
            int y = entry.Cell.Y - microOriginY;
            int z = entry.Cell.Z - microOriginZ;
            Cell blockCell = ToBlockCell(entry.Cell);
            builder.Add(entry.BlockId, x, y, z, cube,
                palette: (ushort)Math.Clamp(layerBase, 0, ushort.MaxValue),
                blockLight: ComputeBlockLightBucket(blockCell, lightSources),
                flags: RayVoxelInstanceFlags.MicroVoxel,
                shapeKey: "shared-micro-cube");
        }

        return builder.Build();

        void AddFullBlock(string blockId, int x, int y, int z, Cell cell)
        {
            if (!layerBases.TryGetValue(blockId, out int layerBase))
                return;

            byte sunlightTop = GetFaceSunlight(x, y, z, 0);
            byte sunlightBottom = GetFaceSunlight(x, y, z, 1);
            byte sunlightPositiveX = GetFaceSunlight(x, y, z, 2);
            byte sunlightNegativeX = GetFaceSunlight(x, y, z, 3);
            byte sunlightPositiveZ = GetFaceSunlight(x, y, z, 4);
            byte sunlightNegativeZ = GetFaceSunlight(x, y, z, 5);
            byte averageSunlight = (byte)((sunlightTop + sunlightBottom +
                sunlightPositiveX + sunlightNegativeX + sunlightPositiveZ +
                sunlightNegativeZ + 3) / 6);

            builder.Add(blockId, x, y, z, cube,
                palette: (ushort)Math.Clamp(layerBase, 0, ushort.MaxValue),
                sunlight: averageSunlight,
                blockLight: ComputeBlockLightBucket(cell, lightSources),
                shapeKey: "shared-full-cube",
                sunlightTop: sunlightTop,
                sunlightBottom: sunlightBottom,
                sunlightPositiveX: sunlightPositiveX,
                sunlightNegativeX: sunlightNegativeX,
                sunlightPositiveZ: sunlightPositiveZ,
                sunlightNegativeZ: sunlightNegativeZ);
        }

        void AddCustomBlock(string blockId, int x, int y, int z,
            Cell cell, RayVoxelCustomShapeSnapshot custom)
        {
            int blockLayer = layerBases.TryGetValue(blockId, out int foundBlockLayer)
                ? foundBlockLayer : 0;
            byte[]? encodedMaterials = null;
            int paletteLayer = blockLayer;
            if (custom.Materials is { Length: RayVoxelShape.VoxelCount } sourceMaterials &&
                custom.MaterialIds is { Length: > 0 } materialIds)
            {
                foreach (string materialId in materialIds)
                    if (layerBases.TryGetValue(materialId, out int materialLayer))
                        paletteLayer = Math.Min(paletteLayer, materialLayer);

                encodedMaterials = new byte[RayVoxelShape.VoxelCount];
                for (int i = 0; i < encodedMaterials.Length; i++)
                {
                    if (!custom.Occupancy[i]) continue;
                    int materialLayer = blockLayer;
                    int materialIndex = sourceMaterials[i];
                    if ((uint)materialIndex < (uint)materialIds.Length &&
                        layerBases.TryGetValue(materialIds[materialIndex], out int mappedLayer))
                        materialLayer = mappedLayer;

                    int relativeLayer = Math.Max(0, materialLayer - paletteLayer);
                    int materialSlot = Math.Clamp((int)Math.Round(relativeLayer / 3.0), 0, 254);
                    encodedMaterials[i] = (byte)(materialSlot + 1);
                }
            }

            byte sunlightTop = GetFaceSunlight(x, y, z, 0);
            byte sunlightBottom = GetFaceSunlight(x, y, z, 1);
            byte sunlightPositiveX = GetFaceSunlight(x, y, z, 2);
            byte sunlightNegativeX = GetFaceSunlight(x, y, z, 3);
            byte sunlightPositiveZ = GetFaceSunlight(x, y, z, 4);
            byte sunlightNegativeZ = GetFaceSunlight(x, y, z, 5);
            byte averageSunlight = (byte)((sunlightTop + sunlightBottom +
                sunlightPositiveX + sunlightNegativeX + sunlightPositiveZ +
                sunlightNegativeZ + 3) / 6);

            builder.Add(blockId, x, y, z, custom.Occupancy,
                materials: encodedMaterials ?? Array.Empty<byte>(),
                palette: (ushort)Math.Clamp(paletteLayer, 0, ushort.MaxValue),
                sunlight: averageSunlight,
                blockLight: ComputeBlockLightBucket(cell, lightSources),
                shapeKey: "custom:" + blockId,
                materialIds: custom.MaterialIds,
                sunlightTop: sunlightTop,
                sunlightBottom: sunlightBottom,
                sunlightPositiveX: sunlightPositiveX,
                sunlightNegativeX: sunlightNegativeX,
                sunlightPositiveZ: sunlightPositiveZ,
                sunlightNegativeZ: sunlightNegativeZ);
        }

        byte GetFaceSunlight(int x, int y, int z, int face)
        {
            int ix = Math.Clamp(x + 1, 1, 16);
            int iy = Math.Clamp(y + 1, 1, 16);
            int iz = Math.Clamp(z + 1, 1, 16);
            int sampleIndex = face switch
            {
                0 => ix + lightWidth * (iy + 1 + lightWidth * iz),
                1 => ix + lightWidth * (iy - 1 + lightWidth * iz),
                2 => ix + 1 + lightWidth * (iy + lightWidth * iz),
                3 => ix - 1 + lightWidth * (iy + lightWidth * iz),
                4 => ix + lightWidth * (iy + lightWidth * (iz + 1)),
                _ => ix + lightWidth * (iy + lightWidth * (iz - 1))
            };
            byte level = ambientLightLevels[sampleIndex];
            return (byte)Math.Clamp((level * 255 + 3) / 7, 0, 255);
        }
    }

    private static bool IsChunkOccupied(byte[] occupancy, int x, int y, int z)
    {
        int ix = x + 1, iy = y + 1, iz = z + 1;
        if ((uint)ix >= 18 || (uint)iy >= 18 || (uint)iz >= 18) return false;
        return occupancy[ix + 18 * (iy + 18 * iz)] != 0;
    }

    [System.Runtime.CompilerServices.InlineArray(RenderChunkSize)]
    private struct SurfaceRows
    {
        private ushort _element0;
    }

    private static void BuildGreedyChunkVertices(
        RenderChunkKey key, BlockCellSnapshot[] cells, byte[] occupancy,
        byte[] ambientLightLevels, BlockLightSource[] lightSources,
        IReadOnlyDictionary<string, int> layerBases, bool greedyMeshing, bool cullHiddenFaces,
        bool ambientOcclusionEnabled, bool sunlightShadingEnabled,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, CancellationToken token)
    {
        // Inline row storage keeps each face mask inside its dictionary entry,
        // avoiding one ushort[] allocation for every block/face/light surface.
        var surfaces = new Dictionary<SurfaceKey, SurfaceRows>(Math.Min(4096, Math.Max(16, cells.Length)));
        int exposedFaceCount = 0;
        foreach (var entry in cells)
        {
            token.ThrowIfCancellationRequested();
            Cell c = entry.Cell;
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase)) continue;
            int x = c.X - key.X * RenderChunkSize;
            int y = c.Y - key.Y * RenderChunkSize;
            int z = c.Z - key.Z * RenderChunkSize;
            // Cull faces before computing skylight. Fully enclosed blocks contribute
            // no geometry and therefore need no skylight lookup or light bucket.
            byte exposedFaces = 0;
            for (int face = 0; face < 6; face++)
            {
                bool hidden = cullHiddenFaces && (face switch
                {
                    0 => IsChunkOccupied(occupancy, x, y + 1, z),
                    1 => IsChunkOccupied(occupancy, x, y - 1, z),
                    2 => IsChunkOccupied(occupancy, x + 1, y, z),
                    3 => IsChunkOccupied(occupancy, x - 1, y, z),
                    4 => IsChunkOccupied(occupancy, x, y, z + 1),
                    _ => IsChunkOccupied(occupancy, x, y, z - 1)
                });
                if (!hidden)
                {
                    exposedFaces |= (byte)(1 << face);
                    exposedFaceCount++;
                }
            }
            if (exposedFaces == 0) continue;

            byte blockLightBucket = ComputeBlockLightBucket(c, lightSources);
            for (int face = 0; face < 6; face++)
            {
                if ((exposedFaces & (1 << face)) == 0) continue;
                // Sample connected-air light directly outside each face.
                // Exterior surfaces stay bright; cave interiors fade from openings.
                int sunlightBucket = sunlightShadingEnabled
                    ? GetFaceAmbientLightLevel(ambientLightLevels, x, y, z, face)
                    : 7;
                int plane, u, v;
                switch (face)
                {
                    case 0: plane = y + 1; u = x; v = z; break;
                    case 1: plane = y; u = x; v = z; break;
                    case 2: plane = x + 1; u = z; v = y; break;
                    case 3: plane = x; u = z; v = y; break;
                    case 4: plane = z + 1; u = x; v = y; break;
                    default: plane = z; u = x; v = y; break;
                }
                // The atlas layer is the actual material identity for this face.
                // Different block IDs can therefore share a greedy mask when their
                // face texture, orientation, plane, and lighting are identical.
                int textureLayer = layerBase + (face switch { 0 => 0, 1 => 1, _ => 2 });
                var surfaceKey = new SurfaceKey(textureLayer, face, plane, sunlightBucket, blockLightBucket);
                ref SurfaceRows rows = ref CollectionsMarshal.GetValueRefOrAddDefault(surfaces, surfaceKey, out _);
                rows[v] |= (ushort)(1 << u);
            }
        }

        // Reserve once using exposed-face count; the shared list also receives
        // microblock vertices so neither mesh path needs a temporary output array.
        int estimatedVertices = (int)Math.Clamp((long)exposedFaceCount * 12L / 11L, 64L, 1_048_576L);
        output.EnsureCapacity(checked(output.Count + estimatedVertices));
        Span<float> cornerAo = stackalloc float[4];
        foreach (var surface in surfaces)
        {
            token.ThrowIfCancellationRequested();
            int textureLayer = surface.Key.TextureLayer;
            SurfaceRows rows = surface.Value;
            for (int v = 0; v < RenderChunkSize; v++)
            {
                for (int u = 0; u < RenderChunkSize; u++)
                {
                    ushort bit = (ushort)(1 << u);
                    if ((rows[v] & bit) == 0) continue;
                    int width = 1;
                    if (greedyMeshing)
                        while (u + width < RenderChunkSize && (rows[v] & (1 << (u + width))) != 0) width++;
                    int widthMask = ((1 << width) - 1) << u;
                    int height = 1;
                    if (greedyMeshing)
                        while (v + height < RenderChunkSize && (rows[v + height] & widthMask) == widthMask) height++;
                    for (int dy = 0; dy < height; dy++) rows[v + dy] = (ushort)(rows[v + dy] & ~widthMask);

                    var quad = CreateGreedyQuad(surface.Key.Face, surface.Key.Plane, u, v, width, height);
                    if (ambientOcclusionEnabled)
                        ComputeGreedyCornerAo(quad, surface.Key.Face, key, occupancy, cornerAo);
                    else
                        cornerAo.Fill(1f);
                    // Store each quad corner once; BuildPacked creates the six triangle indices.
                    for (int i = 0; i < 4; i++)
                    {
                        int vertexIndex = i;
                        Point3D point = quad.GetPoint(vertexIndex);
                        Point uv = quad.GetUv(vertexIndex);
                        float ao = cornerAo[vertexIndex];
                        output.Add(PackedVoxelVertexBuilder.PackVertex(
                            (float)point.X, (float)point.Y, (float)point.Z,
                            (float)quad.Normal.X, (float)quad.Normal.Y, (float)quad.Normal.Z,
                            (float)uv.X, (float)uv.Y, textureLayer, ao,
                            surface.Key.SunlightBucket / 7f,
                            regionOffsetX, regionOffsetY, regionOffsetZ,
                            surface.Key.BlockLightBucket / 255f));
                    }
                }
            }
        }
    }

    private static int BuildBakedBlockVertices(
        RenderChunkKey key, List<BakedBlockInstance> instances, byte[] occupancy, BakedBlockShape?[] shapeAt,
        IReadOnlyDictionary<string, int> layerBases, bool cullHiddenFaces,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, List<PackedVoxelVertex> detailOutput, CancellationToken token)
    {
        var placements = new List<BakedPlacement>(instances.Count);
        foreach (BakedBlockInstance instance in instances)
        {
            if (!layerBases.TryGetValue(instance.BlockId, out int layerBase)) continue;
            placements.Add(new BakedPlacement(
                instance.Cell.X - key.X * RenderChunkSize,
                instance.Cell.Y - key.Y * RenderChunkSize,
                instance.Cell.Z - key.Z * RenderChunkSize,
                layerBase, instance.Shape,
                instance.Shape.Materials?.Select(id => layerBases.TryGetValue(id, out int colorLayer) ? colorLayer : layerBase).ToArray()));
        }
        return BakedChunkMesher.Build(placements,
            (x, y, z) => IsChunkOccupied(occupancy, x, y, z),
            (x, y, z) => shapeAt[x + 1 + 18 * (y + 1 + 18 * (z + 1))],
            static (_, _, _, _) => 7,
            cullHiddenFaces, regionOffsetX, regionOffsetY, regionOffsetZ, output, detailOutput, token);
    }

    private static void BuildSmallBlockChunkVertices(RenderChunkKey key, SmallBlockSnapshot[] cells,
        HashSet<MicroCell> microOccupancy, HashSet<Cell> blockOccupancy,
        IReadOnlyDictionary<string, int> layerBases,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        List<PackedVoxelVertex> output, CancellationToken token)
    {
        const int microChunkSize = RenderChunkSize * 16;
        const float microSize = 1f / 16f;
        int originX = key.X * microChunkSize;
        int originY = key.Y * microChunkSize;
        int originZ = key.Z * microChunkSize;

        // Build one sparse face mask per material/face/plane. This is the same
        // greedy surface strategy used by full-size blocks, scaled to 256 cells.
        // A row is four ulongs so a complete 256-cell row needs no per-cell object.
        var surfaces = new Dictionary<(int Layer, int Face, int Plane), Dictionary<int, ulong[]>>();
        for (int index = 0; index < cells.Length; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            SmallBlockSnapshot entry = cells[index];
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase)) continue;

            int x = entry.Cell.X - originX;
            int y = entry.Cell.Y - originY;
            int z = entry.Cell.Z - originZ;
            for (int face = 0; face < 6; face++)
            {
                MicroCell neighbor = face switch
                {
                    0 => entry.Cell with { Y = entry.Cell.Y + 1 },
                    1 => entry.Cell with { Y = entry.Cell.Y - 1 },
                    2 => entry.Cell with { X = entry.Cell.X + 1 },
                    3 => entry.Cell with { X = entry.Cell.X - 1 },
                    4 => entry.Cell with { Z = entry.Cell.Z + 1 },
                    _ => entry.Cell with { Z = entry.Cell.Z - 1 }
                };
                if (microOccupancy.Contains(neighbor) || blockOccupancy.Contains(ToBlockCell(neighbor)))
                    continue;

                int plane, u, v;
                switch (face)
                {
                    case 0: plane = y + 1; u = x; v = z; break;
                    case 1: plane = y; u = x; v = z; break;
                    case 2: plane = x + 1; u = z; v = y; break;
                    case 3: plane = x; u = z; v = y; break;
                    case 4: plane = z + 1; u = x; v = y; break;
                    default: plane = z; u = x; v = y; break;
                }

                int textureLayer = layerBase + (face switch { 0 => 0, 1 => 1, _ => 2 });
                var surfaceKey = (textureLayer, face, plane);
                if (!surfaces.TryGetValue(surfaceKey, out Dictionary<int, ulong[]>? rows))
                    surfaces[surfaceKey] = rows = new Dictionary<int, ulong[]>();
                if (!rows.TryGetValue(v, out ulong[]? bits))
                    rows[v] = bits = new ulong[4];
                bits[u >> 6] |= 1UL << (u & 63);
            }
        }

        output.EnsureCapacity(checked(output.Count + Math.Max(64, Math.Min(1_048_576, cells.Length * 2))));
        foreach (var surface in surfaces)
        {
            token.ThrowIfCancellationRequested();
            Dictionary<int, ulong[]> rows = surface.Value;
            int face = surface.Key.Face;
            int plane = surface.Key.Plane;
            int textureLayer = surface.Key.Layer;
            for (int v = 0; v < microChunkSize; v++)
            {
                if (!rows.TryGetValue(v, out ulong[]? row)) continue;
                for (int u = 0; u < microChunkSize; u++)
                {
                    ulong bit = 1UL << (u & 63);
                    int word = u >> 6;
                    if ((row[word] & bit) == 0) continue;

                    int width = 1;
                    while (u + width < microChunkSize)
                    {
                        int next = u + width;
                        if ((row[next >> 6] & (1UL << (next & 63))) == 0) break;
                        width++;
                    }

                    int height = 1;
                    while (v + height < microChunkSize &&
                        rows.TryGetValue(v + height, out ulong[]? nextRow) &&
                        HasMicroRun(nextRow, u, width))
                        height++;

                    ulong[] clearMask = CreateMicroRunMask(u, width);
                    for (int dy = 0; dy < height; dy++)
                    {
                        ulong[] occupiedRow = rows[v + dy];
                        for (int wordIndex = 0; wordIndex < 4; wordIndex++)
                            occupiedRow[wordIndex] &= ~clearMask[wordIndex];
                    }

                    GreedyQuad quad = CreateGreedyQuad(face, plane, u, v, width, height);
                    int offsetU = face is 3 or 5 ? (16 - (u + width) % 16) % 16 : u % 16;
                    int offsetV = v % 16;
                    for (int vertex = 0; vertex < 4; vertex++)
                    {
                        Point3D point = quad.GetPoint(vertex);
                        Point uv = quad.GetUv(vertex);
                        output.Add(PackedVoxelVertexBuilder.PackVertex(
                            (float)point.X * microSize, (float)point.Y * microSize, (float)point.Z * microSize,
                            (float)quad.Normal.X, (float)quad.Normal.Y, (float)quad.Normal.Z,
                            (float)(uv.X + offsetU) * microSize, (float)(uv.Y + offsetV) * microSize, textureLayer, 1f, 1f,
                            regionOffsetX, regionOffsetY, regionOffsetZ));
                    }
                }
            }
        }
    }

    private static bool HasMicroRun(ulong[] row, int start, int length)
    {
        for (int offset = 0; offset < length; offset++)
        {
            int x = start + offset;
            if ((row[x >> 6] & (1UL << (x & 63))) == 0) return false;
        }
        return true;
    }

    private static ulong[] CreateMicroRunMask(int start, int length)
    {
        var mask = new ulong[4];
        for (int offset = 0; offset < length; offset++)
        {
            int x = start + offset;
            mask[x >> 6] |= 1UL << (x & 63);
        }
        return mask;
    }

    private static GreedyQuad CreateGreedyQuad(int face, int plane, int u, int v, int width, int height)
    {
        Point3D p0, p1, p2, p3;
        Vector3D normal;
        switch (face)
        {
            case 0:
                p0 = new(u, plane, v); p1 = new(u, plane, v + height);
                p2 = new(u + width, plane, v + height); p3 = new(u + width, plane, v);
                normal = new(0, 1, 0); break;
            case 1:
                p0 = new(u, plane, v + height); p1 = new(u, plane, v);
                p2 = new(u + width, plane, v); p3 = new(u + width, plane, v + height);
                normal = new(0, -1, 0); break;
            case 2:
                p0 = new(plane, v, u); p1 = new(plane, v + height, u);
                p2 = new(plane, v + height, u + width); p3 = new(plane, v, u + width);
                normal = new(1, 0, 0); break;
            case 3:
                p0 = new(plane, v, u + width); p1 = new(plane, v + height, u + width);
                p2 = new(plane, v + height, u); p3 = new(plane, v, u);
                normal = new(-1, 0, 0); break;
            case 4:
                p0 = new(u, v, plane); p1 = new(u + width, v, plane);
                p2 = new(u + width, v + height, plane); p3 = new(u, v + height, plane);
                normal = new(0, 0, 1); break;
            default:
                p0 = new(u + width, v, plane); p1 = new(u, v, plane);
                p2 = new(u, v + height, plane); p3 = new(u + width, v + height, plane);
                normal = new(0, 0, -1); break;
        }

        Point uv0, uv1, uv2, uv3;
        switch (face)
        {
            case 0:
            case 2:
                uv0 = new(0, 0); uv1 = new(0, height); uv2 = new(width, height); uv3 = new(width, 0); break;
            case 1:
                uv0 = new(0, height); uv1 = new(0, 0); uv2 = new(width, 0); uv3 = new(width, height); break;
            case 3:
                uv0 = new(width, 0); uv1 = new(width, height); uv2 = new(0, height); uv3 = new(0, 0); break;
            case 4:
                uv0 = new(0, 0); uv1 = new(width, 0); uv2 = new(width, height); uv3 = new(0, height); break;
            default:
                uv0 = new(width, 0); uv1 = new(0, 0); uv2 = new(0, height); uv3 = new(width, height); break;
        }
        return new GreedyQuad(p0, p1, p2, p3, normal, uv0, uv1, uv2, uv3);
    }

    private static void ComputeGreedyCornerAo(
        GreedyQuad quad, int face, RenderChunkKey key, byte[] occupancy, Span<float> cornerAo)
    {
        // The face-axis mapping and quad bounds are invariant across all four corners.
        // Compute them once instead of repeating four point scans per quad.
        int normalAxis = face switch { 2 or 3 => 0, 0 or 1 => 1, _ => 2 };
        int uAxis = face is 2 or 3 ? 2 : 0;
        int vAxis = face is 0 or 1 ? 2 : 1;
        double minU = double.PositiveInfinity, minV = double.PositiveInfinity;
        for (int i = 0; i < 4; i++)
        {
            Point3D quadPoint = quad.GetPoint(i);
            double u = PointAxisValue(quadPoint, uAxis);
            double v = PointAxisValue(quadPoint, vAxis);
            if (u < minU) minU = u;
            if (v < minV) minV = v;
        }

        Vector3D normal = face switch
        {
            0 => new Vector3D(0, 1, 0), 1 => new Vector3D(0, -1, 0),
            2 => new Vector3D(1, 0, 0), 3 => new Vector3D(-1, 0, 0),
            4 => new Vector3D(0, 0, 1), _ => new Vector3D(0, 0, -1)
        };

        for (int corner = 0; corner < 4; corner++)
        {
            Point3D point = quad.GetPoint(corner);
            int signU = Math.Abs(PointAxisValue(point, uAxis) - minU) < 0.0001 ? -1 : 1;
            int signV = Math.Abs(PointAxisValue(point, vAxis) - minV) < 0.0001 ? -1 : 1;
            int localNormal = (int)Math.Floor(PointAxisValue(point, normalAxis) + VectorAxisValue(normal, normalAxis) * 0.001);
            int localU = (int)Math.Floor(PointAxisValue(point, uAxis) + (signU < 0 ? 0.001 : -0.001));
            int localV = (int)Math.Floor(PointAxisValue(point, vAxis) + (signV < 0 ? 0.001 : -0.001));
            int baseX = (normalAxis == 0 ? localNormal : uAxis == 0 ? localU : localV);
            int baseY = (normalAxis == 1 ? localNormal : uAxis == 1 ? localU : localV);
            int baseZ = (normalAxis == 2 ? localNormal : uAxis == 2 ? localU : localV);
            bool sideU = IsChunkOccupied(occupancy,
                baseX + (uAxis == 0 ? signU : 0),
                baseY + (uAxis == 1 ? signU : 0),
                baseZ + (uAxis == 2 ? signU : 0));
            bool sideV = IsChunkOccupied(occupancy,
                baseX + (vAxis == 0 ? signV : 0),
                baseY + (vAxis == 1 ? signV : 0),
                baseZ + (vAxis == 2 ? signV : 0));
            bool cornerOccupied = IsChunkOccupied(occupancy,
                baseX + (uAxis == 0 ? signU : 0) + (vAxis == 0 ? signV : 0),
                baseY + (uAxis == 1 ? signU : 0) + (vAxis == 1 ? signV : 0),
                baseZ + (uAxis == 2 ? signU : 0) + (vAxis == 2 ? signV : 0));
            float value = sideU && sideV
                ? 0.60f
                : 1.0f - (sideU ? 0.13f : 0f) - (sideV ? 0.13f : 0f) - (cornerOccupied ? 0.18f : 0f);
            cornerAo[corner] = Math.Clamp(value, 0.55f, 1f);
        }
    }

    private static Cell OffsetCell(Cell cell, int axis, int amount) => axis switch
    {
        0 => cell with { X = cell.X + amount },
        1 => cell with { Y = cell.Y + amount },
        _ => cell with { Z = cell.Z + amount }
    };

    private static double PointAxisValue(Point3D point, int axis) => axis switch { 0 => point.X, 1 => point.Y, _ => point.Z };
    private static double VectorAxisValue(Vector3D vector, int axis) => axis switch { 0 => vector.X, 1 => vector.Y, _ => vector.Z };

    private void ApplyChunkBuildResult(RenderChunkKey key, long version, IndexedChunkMesh mesh)
    {
        if (!_openGlAvailable || _renderShutdown.IsCancellationRequested || !_chunkBuildVersions.IsCurrent(key, version)) return;
        _chunkDirtySince.Remove(key);
        _renderBackend.SetChunkMesh(key.X, key.Y, key.Z, mesh);
        OpenGlViewport.InvalidateVisual();
    }

    private bool IsChunkWithinRenderRange(RenderChunkKey key, int cameraChunkX, int cameraChunkY, int cameraChunkZ,
        int horizontalRadiusChunks, int verticalRadiusChunks)
    {
        long dx = (long)key.X - cameraChunkX;
        long dy = Math.Abs((long)key.Y - cameraChunkY);
        long dz = (long)key.Z - cameraChunkZ;
        long radiusSquared = (long)horizontalRadiusChunks * horizontalRadiusChunks;
        return dx * dx + dz * dz <= radiusSquared && dy <= verticalRadiusChunks;
    }

    private bool HasUnbuiltChunksInRenderRange(int cameraChunkX, int cameraChunkY, int cameraChunkZ,
        int horizontalRadiusChunks, int verticalRadiusChunks)
    {
        foreach (var key in _cachedRenderChunkKeys)
        {
            if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                horizontalRadiusChunks, verticalRadiusChunks)) continue;
            if (_chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key)) continue;
            return true;
        }
        return false;
    }

    private void ScheduleChunkStreaming()
    {
        if (!_openGlAvailable || !_renderChunksEnabled || _renderShutdown.IsCancellationRequested || !_chunkBuildQueueDirty) return;
        EnsureWorkerSchedulerSampling();
        if (!_chunkStreamingTimer.IsEnabled) _chunkStreamingTimer.Start();
    }

    private void RequestChunkPrioritySort(int cameraChunkX, int cameraChunkY, int cameraChunkZ)
    {
        _lastChunkPrioritySortX = cameraChunkX;
        _lastChunkPrioritySortY = cameraChunkY;
        _lastChunkPrioritySortZ = cameraChunkZ;
        _chunkPrioritySortRefreshPending = false;
        RenderChunkKey[] keys = GetRenderableChunkKeys();
        int revision = ++_chunkPrioritySortRevision;
        _chunkPrioritySortPending = true;
        _chunkStreamingTimer.Stop();

        _ = Task.Run(() =>
        {
            Array.Sort(keys, (left, right) =>
            {
                long leftX = (long)left.X - cameraChunkX;
                long leftY = (long)left.Y - cameraChunkY;
                long leftZ = (long)left.Z - cameraChunkZ;
                long rightX = (long)right.X - cameraChunkX;
                long rightY = (long)right.Y - cameraChunkY;
                long rightZ = (long)right.Z - cameraChunkZ;
                long leftDistance = leftX * leftX + leftY * leftY + leftZ * leftZ;
                long rightDistance = rightX * rightX + rightY * rightY + rightZ * rightZ;
                int comparison = leftDistance.CompareTo(rightDistance);
                if (comparison != 0) return comparison;
                comparison = left.Y.CompareTo(right.Y);
                if (comparison != 0) return comparison;
                comparison = left.Z.CompareTo(right.Z);
                return comparison != 0 ? comparison : left.X.CompareTo(right.X);
            });

            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (revision != _chunkPrioritySortRevision || _renderShutdown.IsCancellationRequested)
                        return;
                    _cachedRenderChunkKeys = keys;
                    _chunkPrioritySortPending = false;
                    _chunkBuildQueueDirty = true;
                    if (_chunkPrioritySortRefreshPending)
                    {
                        _chunkPrioritySortRefreshPending = false;
                        Point3D latestCamera = GetBuildPriorityCameraPosition();
                        RequestChunkPrioritySort(
                            (int)Math.Floor(latestCamera.X / RenderChunkSize),
                            (int)Math.Floor(latestCamera.Y / RenderChunkSize),
                            (int)Math.Floor(latestCamera.Z / RenderChunkSize));
                        return;
                    }
                    UpdateChunkVisibility();
                }));
            }
            catch (InvalidOperationException) { }
        });
    }

    private void UpdateChunkVisibility(bool force = false)
    {
        if (!_openGlAvailable || _renderShutdown.IsCancellationRequested ||
            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        // Camera motion can cross chunk boundaries inside the OpenGL render callback.
        // Defer the world/index scans and queue maintenance to a coalesced Background
        // dispatcher task so the current frame can finish without streaming work inline.
        if (force)
            Interlocked.Exchange(ref _chunkVisibilityForcePending, 1);
        if (Interlocked.Exchange(ref _chunkVisibilityUpdatePending, 1) != 0)
            return;

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref _chunkVisibilityUpdatePending, 0);
                bool forceUpdate = Interlocked.Exchange(ref _chunkVisibilityForcePending, 0) != 0;
                if (!_openGlAvailable || _renderShutdown.IsCancellationRequested)
                    return;

                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try { UpdateChunkVisibilityCore(forceUpdate); }
                finally
                {
                    _performancePhases.RecordChunkVisibility(
                        (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _chunkVisibilityUpdatePending, 0);
            Interlocked.Exchange(ref _chunkVisibilityForcePending, 0);
        }
    }

    private int WorkerSlotLimit => Math.Min(_cpuWorkerScheduler.CurrentLimit, MemoryBudget.MaxMeshWorkers);

    private void UpdateChunkVisibilityCore(bool force)
    {
        if (!_renderChunksEnabled)
        {
            _chunkStreamingTimer.Stop();
            _chunkBuildQueueDirty = true;
            return;
        }

        MemoryBudget.Sample();
        Point3D camera = GetBuildPriorityCameraPosition();
        int cameraChunkX = (int)Math.Floor(camera.X / RenderChunkSize);
        int cameraChunkY = (int)Math.Floor(camera.Y / RenderChunkSize);
        int cameraChunkZ = (int)Math.Floor(camera.Z / RenderChunkSize);
        int horizontalRadiusChunks = HorizontalRenderDistanceChunks;
        int verticalRadiusChunks = VerticalRenderDistanceChunks;
        int streamHorizontalRadiusChunks = horizontalRadiusChunks + MemoryBudget.RetentionBufferChunks;
        int streamVerticalRadiusChunks = verticalRadiusChunks + MemoryBudget.RetentionBufferChunks;
        bool manifestChanged = _publishedChunkManifestRevision != _chunkManifestRevision;
        bool cameraChunkChanged = cameraChunkX != _lastStreamCameraChunkX ||
            cameraChunkY != _lastStreamCameraChunkY || cameraChunkZ != _lastStreamCameraChunkZ;
        bool rangeChanged = horizontalRadiusChunks != _lastStreamRenderRadius ||
            verticalRadiusChunks != _lastStreamVerticalRenderRadius;

        if (manifestChanged)
            _publishedChunkManifestRevision = _chunkManifestRevision;

        long sortDx = (long)cameraChunkX - _lastChunkPrioritySortX;
        long sortDy = (long)cameraChunkY - _lastChunkPrioritySortY;
        long sortDz = (long)cameraChunkZ - _lastChunkPrioritySortZ;
        bool prioritySortDue = _cachedRenderChunkKeys.Length == 0 ||
            manifestChanged || rangeChanged || force ||
            sortDx * sortDx + sortDy * sortDy + sortDz * sortDz >= 16;

        // Streaming retention still updates at every 16-block boundary, but the
        // full all-chunk priority sort only refreshes after four chunks of travel
        // or a world/range change.
        if (manifestChanged || cameraChunkChanged || rangeChanged || force)
        {
            _lastStreamCameraChunkX = cameraChunkX;
            _lastStreamCameraChunkY = cameraChunkY;
            _lastStreamCameraChunkZ = cameraChunkZ;
            _lastStreamRenderRadius = horizontalRadiusChunks;
            _lastStreamVerticalRenderRadius = verticalRadiusChunks;
            _chunkBuildQueueDirty = true;
            if (prioritySortDue)
            {
                if (_chunkPrioritySortPending)
                    _chunkPrioritySortRefreshPending = true;
                else
                    RequestChunkPrioritySort(cameraChunkX, cameraChunkY, cameraChunkZ);
            }
        }

        if (_chunkPrioritySortPending) return;

        if (!manifestChanged && !cameraChunkChanged && !rangeChanged && !force &&
            (!_chunkBuildQueueDirty || _chunkStreamingTimer.IsEnabled))
            return;

        // Retain and prebuild one chunk ring beyond the visible radius. This prevents
        // chunks at the edge of the view from being evicted and rebuilt as the player
        // moves across chunk boundaries, while keeping residency bounded.
        bool removedAny = false;
        _chunkMeshRemovalBuffer.Clear();
        foreach (var key in _chunkMeshesKnown)
            if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                streamHorizontalRadiusChunks, streamVerticalRadiusChunks))
                _chunkMeshRemovalBuffer.Add(key);
        foreach (var key in _chunkMeshRemovalBuffer)
        {
            RemoveChunkVisual(key, invalidateViewport: false);
            removedAny = true;
        }

        _urgentChunkRemovalBuffer.Clear();
        foreach (var key in _urgentChunkBuilds)
            if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                streamHorizontalRadiusChunks, streamVerticalRadiusChunks))
                _urgentChunkRemovalBuffer.Add(key);
        foreach (var key in _urgentChunkRemovalBuffer)
            _urgentChunkBuilds.Remove(key);
        if (removedAny) OpenGlViewport?.InvalidateVisual();

        // A chunk is considered in-flight until both CPU meshing and its GPU upload
        // are complete. This hard cap prevents an unbounded queue of completed meshes
        // from accumulating while the renderer is catching up.
        int activeBuilds = Volatile.Read(ref _activeChunkBuildJobs);
        int pendingUploads = _renderBackend.PendingChunkUploadCount;
        int outstanding = Math.Max(_chunkBuildCancellations.Count, activeBuilds) + pendingUploads;
        int cpuSlots = Math.Max(0, WorkerSlotLimit - activeBuilds);
        int pipelineSlots = Math.Max(0, MemoryBudget.MaxLoadsInFlight - outstanding);
        int buildSlots = Math.Min(cpuSlots, pipelineSlots);
        int queued = 0;
        long nowTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        long nextDispatch = Interlocked.Read(ref _nextChunkStreamDispatchTimestamp);
        bool delayElapsed = nextDispatch == 0 || nowTimestamp >= nextDispatch;
        if (buildSlots > 0 && delayElapsed)
        {
            // QueueChunkBuild captures its immutable mesh snapshot synchronously on
            // the UI thread. Bound cumulative snapshot preparation per dispatcher
            // pass so several expensive chunks cannot monopolize one frame.
            const double snapshotPreparationBudgetMs = 4.0;
            long snapshotBudgetStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            long snapshotBudgetTicks = (long)(snapshotPreparationBudgetMs *
                System.Diagnostics.Stopwatch.Frequency / 1000.0);
            foreach (var key in _cachedRenderChunkKeys)
            {
                if (queued > 0 &&
                    System.Diagnostics.Stopwatch.GetTimestamp() - snapshotBudgetStarted >= snapshotBudgetTicks)
                    break;
                if (!IsChunkWithinRenderRange(key, cameraChunkX, cameraChunkY, cameraChunkZ,
                    streamHorizontalRadiusChunks, streamVerticalRadiusChunks)) continue;
                if (_chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key)) continue;
                if (!MemoryBudget.CanAdmitChunk()) break;
                QueueChunkBuild(key, bypassDebounce: true);
                queued++;
                if (queued >= buildSlots) break;
            }
            if (queued > 0)
                Interlocked.Exchange(ref _nextChunkStreamDispatchTimestamp,
                    nowTimestamp + (long)(ChunkStreamDelayMilliseconds * System.Diagnostics.Stopwatch.Frequency / 1000.0));
        }

        bool hasMoreInRange = HasUnbuiltChunksInRenderRange(cameraChunkX, cameraChunkY, cameraChunkZ,
            streamHorizontalRadiusChunks, streamVerticalRadiusChunks);
        bool hasUrgentInRange = _urgentChunkBuilds.Any(key => IsChunkWithinRenderRange(key,
            cameraChunkX, cameraChunkY, cameraChunkZ, streamHorizontalRadiusChunks, streamVerticalRadiusChunks));
        _chunkBuildQueueDirty = hasMoreInRange || hasUrgentInRange;
        if (_chunkBuildQueueDirty) ScheduleChunkStreaming();
        else _chunkStreamingTimer.Stop();
    }

    private void CreateStarterBuild()
    {
        var grass = FindBlock("grass_block");
        var stone = FindBlock("stone");
        var white = FindBlock("white_wool");
        var red = FindBlock("red_wool");
        var cyan = FindBlock("cyan_concrete");
        for (int x = 5; x <= 10; x++)
            for (int z = 5; z <= 10; z++) _voxels[new Cell(x, 0, z)] = grass;
        for (int x = 6; x <= 9; x++)
            for (int z = 6; z <= 9; z++) _voxels[new Cell(x, 1, z)] = stone;
        for (int y = 2; y <= 3; y++)
        {
            _voxels[new Cell(6, y, 6)] = white;
            _voxels[new Cell(9, y, 6)] = white;
            _voxels[new Cell(6, y, 9)] = white;
            _voxels[new Cell(9, y, 9)] = white;
            _voxels[new Cell(7, y, 6)] = cyan;
            _voxels[new Cell(8, y, 6)] = cyan;
        }
        for (int x = 6; x <= 9; x++)
            for (int z = 6; z <= 9; z++) _voxels[new Cell(x, 4, z)] = red;
    }

    private BlockDefinition FindBlock(string id) => _blocks.First(b => b.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

}
