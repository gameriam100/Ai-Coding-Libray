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
    private void InitializeWorldView()
    {
        // The native OpenTK host owns the viewport. Camera metadata remains in
        // WPF camera classes because raycasting and selection projection use it.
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

    private static MicroVoxelRegionBounds GetMicroPageBounds(MicroCell cell)
    {
        int pageX = FloorDiv(cell.X, 16);
        int pageY = FloorDiv(cell.Y, 16);
        int pageZ = FloorDiv(cell.Z, 16);
        int minX = checked(pageX * 16);
        int minY = checked(pageY * 16);
        int minZ = checked(pageZ * 16);
        return new MicroVoxelRegionBounds(
            minX, minY, minZ,
            checked(minX + 15), checked(minY + 15), checked(minZ + 15));
    }

    private static MicroVoxelRegionBounds GetMicroRenderChunkBounds(RenderChunkKey key)
    {
        const int microChunkEdge = RenderChunkSize * 16;
        long minX = (long)key.X * microChunkEdge;
        long minY = (long)key.Y * microChunkEdge;
        long minZ = (long)key.Z * microChunkEdge;
        return new MicroVoxelRegionBounds(
            (int)Math.Max(int.MinValue, minX),
            (int)Math.Max(int.MinValue, minY),
            (int)Math.Max(int.MinValue, minZ),
            (int)Math.Min(int.MaxValue, minX + microChunkEdge - 1L),
            (int)Math.Min(int.MaxValue, minY + microChunkEdge - 1L),
            (int)Math.Min(int.MaxValue, minZ + microChunkEdge - 1L));
    }

    private static IEnumerable<RenderChunkKey> GetMicroRenderChunkKeys(MicroVoxelRegionBounds bounds)
    {
        const int microChunkEdge = RenderChunkSize * 16;
        int minX = FloorDiv(bounds.MinX, microChunkEdge);
        int minY = FloorDiv(bounds.MinY, microChunkEdge);
        int minZ = FloorDiv(bounds.MinZ, microChunkEdge);
        int maxX = FloorDiv(bounds.MaxX, microChunkEdge);
        int maxY = FloorDiv(bounds.MaxY, microChunkEdge);
        int maxZ = FloorDiv(bounds.MaxZ, microChunkEdge);
        for (long y = minY; y <= maxY; y++)
        for (long z = minZ; z <= maxZ; z++)
        for (long x = minX; x <= maxX; x++)
            yield return new RenderChunkKey((int)x, (int)y, (int)z);
    }

    private bool HasRenderableCells(RenderChunkKey key)
    {
        if (_cellsByChunk.TryGetValue(key, out var blocks) && blocks.Count > 0)
        {
            int minX = checked(key.X * RenderChunkSize);
            int minY = checked(key.Y * RenderChunkSize);
            int minZ = checked(key.Z * RenderChunkSize);
            int maxX = checked(minX + RenderChunkSize - 1);
            int maxY = checked(minY + RenderChunkSize - 1);
            int maxZ = checked(minZ + RenderChunkSize - 1);
            if (_hierarchicalVoxelWorld.IntersectsOccupiedBox(
                VoxelResolution.WholeBlock,
                minX, minY, minZ, maxX, maxY, maxZ))
                return true;
        }

        if (_smallCellsByChunk.TryGetValue(key, out var microBlocks) &&
            microBlocks.Count > 0 &&
            _hierarchicalVoxelWorld.IntersectsOccupiedCells(
                VoxelResolution.MicroVoxel,
                microBlocks.Select(static cell => (cell.X, cell.Y, cell.Z))))
            return true;

        // Descriptor-only regions are not represented in the materialized-cell
        // candidate set. Keep their immutable bounds as candidates without
        // expanding the compressed region into per-cell entries.
        return _smallVoxels.HasCompressedRegionIn(GetMicroRenderChunkBounds(key));
    }

    private RenderChunkKey[] GetRenderableChunkKeys(
        int cameraChunkX, int cameraChunkY, int cameraChunkZ,
        int horizontalRadiusChunks, int verticalRadiusChunks)
    {
        bool WithinCandidateWindow(RenderChunkKey key) =>
            ChunkVisibilityCandidateFilter.IsWithinRenderRange(
                (long)key.X - cameraChunkX,
                (long)key.Y - cameraChunkY,
                (long)key.Z - cameraChunkZ,
                horizontalRadiusChunks, verticalRadiusChunks);

        var keys = new HashSet<RenderChunkKey>();
        foreach (RenderChunkKey key in _cellsByChunk.Keys)
            if (WithinCandidateWindow(key))
                keys.Add(key);
        foreach (RenderChunkKey key in _smallCellsByChunk.Keys)
            if (WithinCandidateWindow(key))
                keys.Add(key);

        // Clip descriptor bounds to the current camera streaming window first.
        // A region may cover billions of logical microvoxels or millions of
        // render chunks; never enumerate its entire world-space extent for a
        // priority sort when only the bounded nearby window can be streamed.
        foreach (MicroVoxelRegionDescriptor descriptor in _smallVoxels.CaptureCompressedRegions())
        {
            if (!ChunkVisibilityCandidateFilter.TryGetClippedMicroChunkBounds(
                descriptor.Bounds,
                cameraChunkX, cameraChunkY, cameraChunkZ,
                horizontalRadiusChunks, verticalRadiusChunks,
                out RenderChunkKeyBounds clipped))
                continue;

            for (long y = clipped.MinY; y <= clipped.MaxY; y++)
            for (long z = clipped.MinZ; z <= clipped.MaxZ; z++)
            for (long x = clipped.MinX; x <= clipped.MaxX; x++)
            {
                var key = new RenderChunkKey((int)x, (int)y, (int)z);
                if (WithinCandidateWindow(key))
                    keys.Add(key);
            }
        }

        return keys.Where(HasRenderableCells).ToArray();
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

        // Only materialized pages belong in the sparse per-cell render index.
        // Descriptor-backed regions remain compressed and are added as bounded
        // chunk candidates by GetRenderableChunkKeys; player collision queries
        // consult the descriptor index directly.
        foreach (KeyValuePair<MicroCell, ushort> entry in _smallVoxels.EnumerateMaterializedCells())
        {
            MicroCell cell = entry.Key;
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

}
