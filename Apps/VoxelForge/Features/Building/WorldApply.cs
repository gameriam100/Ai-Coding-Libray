using System.Numerics;
using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

/// <summary>
/// Bulk edits (placing, tools, undo, redo): capture what is there, work out the new
/// state and everything derived from it off the UI thread, then swap it in at once.
/// The UI thread only assigns finished pages, so no chunk is ever half written and
/// each one is rebuilt once.
/// </summary>
public partial class MainWindow
{
    private sealed record PreparedEdit(
        EditSource Source,
        EditStep Target,
        EditAnalysis Analysis,
        Dictionary<RenderChunkKey, HashSet<MicroCell>> MicroIndex,
        List<(Cell Cell, ReadOnlyMemory<ulong>? Shape)> Custom,
        Dictionary<ColumnKey, PreparedSection> Sections);

    /// <summary>A section with this many changed columns is swapped whole.</summary>
    private const int WholeSectionColumns = 64;

    private const int ImmediateRebuildChunks = 64;
    private EditWorld EditBounds => _isBuildingCustomBlock
        ? new(16, 15, Lowest: 0)
        : new(WorldHeight, MaxHorizontalBlockCoordinate);
    /// <summary>The chunks the last swapped edit changed, nearest first.</summary>
    private RenderChunkKey[] _swappedChunks = [];

    /// <summary>The present values of the given block columns, and of all pages, regions and lights.</summary>
    private EditSource CaptureEditSource(IEnumerable<ColumnKey> columns)
    {
        var source = new EditSource();
        foreach (ColumnKey key in columns)
            source.Columns.Add(key, _voxels.Storage.CaptureColumn(key));
        if (_smallVoxels.HasAny)
        {
            source.Pages = _smallVoxels.CapturePages();
            source.Regions = (MicroVoxelRegionDescriptor[])_smallVoxels.CaptureCompressedRegions();
            source.RegionCells = _smallVoxels.CompressedCellCount;
        }
        foreach (KeyValuePair<Cell, BlockAttributeState> pair in _blockAttributes)
            source.Lights.Add(pair.Key, new LightValue(pair.Value.LightEnabled, pair.Value.LightRange));
        return source;
    }

    /// <summary>Custom block shapes by material id, for the collision map.</summary>
    private Dictionary<ushort, bool[]> CaptureCustomShapes()
    {
        var shapes = new Dictionary<ushort, bool[]>();
        for (int id = 1; id <= ushort.MaxValue && _materials.TryGetBlock((ushort)id, out BlockDefinition? block); id++)
            if (block!.CustomShapeVoxels is { Length: RayShapeData.VoxelCount } voxels)
                shapes.Add((ushort)id, voxels);
        return shapes;
    }

    /// <summary>Safe on a worker: reads only its arguments.</summary>
    private static PreparedEdit PrepareEdit(EditSource source, EditStep target,
        Dictionary<ushort, bool[]> shapes, CustomShapeCollisionMap collision, CancellationToken token = default)
    {
        EditAnalysis analysis = EditAnalysis.Analyze(source, target, WorldHeight, LightPadding,
            shapes.Keys.ToHashSet(), token);

        var micro = new Dictionary<RenderChunkKey, HashSet<MicroCell>>(analysis.MicroChunks.Count);
        foreach ((Cell chunk, List<(Cell Block, MicroPageData Page)> pages) in analysis.MicroChunks)
        {
            token.ThrowIfCancellationRequested();
            var cells = new HashSet<MicroCell>(pages.Sum(page => page.Page.Count));
            foreach ((Cell block, MicroPageData page) in pages)
                for (int word = 0; word < MicroPageData.WordCount; word++)
                    for (ulong bits = page.Occupancy[word]; bits != 0; bits &= bits - 1)
                    {
                        int index = (word << 6) + BitOperations.TrailingZeroCount(bits);
                        cells.Add(new MicroCell(block.X * 16 + (index & 15), block.Y * 16 + (index >> 8),
                            block.Z * 16 + ((index >> 4) & 15)));
                    }
            micro.Add(new RenderChunkKey(chunk.X, chunk.Y, chunk.Z), cells);
        }

        var packed = new Dictionary<ushort, ReadOnlyMemory<ulong>>();
        var custom = new List<(Cell, ReadOnlyMemory<ulong>?)>(analysis.CustomCells.Count);
        foreach ((Cell cell, ushort type) in analysis.CustomCells)
        {
            if (!shapes.TryGetValue(type, out bool[]? voxels)) { custom.Add((cell, null)); continue; }
            if (!packed.TryGetValue(type, out ReadOnlyMemory<ulong> shape))
                packed[type] = shape = collision.CreateSnapshot(voxels);
            custom.Add((cell, shape));
        }
        var sections = new Dictionary<ColumnKey, PreparedSection>();
        foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) in target.Columns)
        {
            if (column.Count < WholeSectionColumns) continue;
            token.ThrowIfCancellationRequested();
            sections.Add(key, RleVoxelStorage.PrepareSection(source.Columns[key], column));
        }
        return new PreparedEdit(source, target, analysis, micro, custom, sections);
    }

    /// <summary>
    /// Puts a prepared edit in place in one go (the storages journal the old values for
    /// undo) and queues each affected chunk for one rebuild, nearest first. The caller
    /// checks that the world has not changed since the capture.
    /// </summary>
    private void SwapInEdit(PreparedEdit edit)
    {
        EditStep target = edit.Target;
        EditAnalysis analysis = edit.Analysis;

        foreach ((ColumnKey key, Dictionary<int, RleVoxelRun[]?> column) in target.Columns)
        {
            if (edit.Sections.TryGetValue(key, out PreparedSection? whole) && _voxels.Storage.TrySwapSection(key, whole))
                continue;
            foreach ((int index, RleVoxelRun[]? runs) in column)
                _voxels.Storage.SetRuns(key, index, runs);
        }
        foreach ((Cell block, MicroPageData? page) in target.Pages)
        {
            _smallVoxels.SwapPage(block, page);
            _microCollisionOccupancy.SetChunk(block, page?.Occupancy);
        }
        if (target.Regions is { } regions) _smallVoxels.SwapRegions(regions, target.RegionCells);
        foreach ((Cell cell, LightValue? light) in target.Lights)
        {
            if (light is { } value) _blockAttributes[cell] = new BlockAttributeState(value.Enabled, value.Range);
            else _blockAttributes.Remove(cell);
        }

        foreach ((Cell chunk, List<RleVoxelSpan> spans) in analysis.Spans)
        {
            var key = new RenderChunkKey(chunk.X, chunk.Y, chunk.Z);
            if (spans.Count == 0) _cellsByChunk.Remove(key);
            else _cellsByChunk[key] = spans;
            _collisionOccupancy.SetChunk(chunk, analysis.Collision[chunk]);
        }
        foreach ((Cell cell, ReadOnlyMemory<ulong>? shape) in edit.Custom)
        {
            if (shape is { } packed) _customShapeCollision.SetPacked(cell, packed);
            else _customShapeCollision.Remove(cell);
        }
        foreach ((RenderChunkKey key, HashSet<MicroCell> cells) in edit.MicroIndex)
        {
            if (cells.Count == 0) _smallCellsByChunk.Remove(key);
            else _smallCellsByChunk[key] = cells;
        }
        if (_attributeSelectedBlocks.Count > 0) _attributeSelectedBlocks.RemoveWhere(cell => !_voxels.ContainsKey(cell));

        // 64³ regions of the lazy hierarchy are read again when next asked.
        _hierarchicalVoxelWorld.InvalidateRegions(VoxelResolution.WholeBlock, analysis.Spans.Keys
            .Select(chunk => new HierarchicalVoxelChunkKey(chunk.X >> 2, chunk.Y >> 2, chunk.Z >> 2)).Distinct());
        if (analysis.RegionsChanged) _hierarchicalVoxelWorld.Invalidate(VoxelResolution.MicroVoxel);
        else _hierarchicalVoxelWorld.InvalidateRegions(VoxelResolution.MicroVoxel, target.Pages.Keys
            .Select(block => new HierarchicalVoxelChunkKey(block.X >> 2, block.Y >> 2, block.Z >> 2)).Distinct());

        _chunkManifestRevision++;
        _chunkBuildQueueDirty = true;
        _voxelRevision++;
        _lastPreviewSignature = null;

        static RenderChunkKey Key(Cell chunk) => new(chunk.X, chunk.Y, chunk.Z);
        var dirty = analysis.Dirty.Select(Key).ToHashSet();
        foreach (Cell chunk in analysis.LightNear)
            if (_chunksWithCoveredAir.Contains(Key(chunk))) dirty.Add(Key(chunk));
        var primary = analysis.Primary.Select(Key).ToHashSet();
        if (analysis.LargeRegionChanges.Count > 0)
            AccumulateCompressedMicroRegionChunkKeys(analysis.LargeRegionChanges, primary, dirty);

        Point3D camera = GetBuildPriorityCameraPosition();
        RenderChunkKey[] nearestFirst = primary.OrderBy(key => ChunkDistanceMath.GetChunkCenterDistanceSquared(
            key.X, key.Y, key.Z, camera.X, camera.Y, camera.Z, RenderChunkSize)).ToArray();
        _swappedChunks = nearestFirst;
        // Queuing hundreds of chunks at once snapshots them in one go and floods the
        // upload; a large edit leaves them to the streaming, which also goes nearest first.
        RefreshDirtyChunkSet(dirty, nearestFirst, immediateBuild: dirty.Count <= ImmediateRebuildChunks,
            updatePreview: !_isInteractive, startDebounceOnImmediate: false);
    }

    /// <summary>True while the chunk still shows what was there before the last change.</summary>
    private bool AwaitsRebuild(RenderChunkKey key) =>
        HasRenderableCells(key) && (!_chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key));
}
