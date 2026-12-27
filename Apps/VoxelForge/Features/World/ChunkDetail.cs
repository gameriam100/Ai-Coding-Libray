using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

// How much of a chunk is built. A chunk seen only through its region's far mesh needs far
// data and nothing else; it is built in full before that region can be drawn from chunks.
public partial class MainWindow
{
    /// <summary>Chunks whose last build made far data only.</summary>
    private readonly HashSet<RenderChunkKey> _farOnlyChunks = new();
    private readonly List<RenderChunkKey> _farOnlyUpgradeBuffer = new();
    private readonly List<int> _deferredUpgrades = new();
    // Far-only chunks that need more, to be sent back once their build has arrived.
    private readonly HashSet<RenderChunkKey> _awaitingUpgrade = new();
    // The camera, its lead and the switch distance the far-only choices were made with.
    private (Point3D Eye, Vector3D Lead, float Switch) _detailView;

    /// <summary>Blocks beyond which a region is drawn as one far mesh; 0 when it never is.</summary>
    private float FarSwitchDistance(int pixelWidth) =>
        _microvoxelLodEnabled && CurrentCamera is PerspectiveCamera camera
            ? RegionLod.SwitchDistance(pixelWidth * _renderResolutionScale, camera.FieldOfView * Math.PI / 180.0,
                _hardwareTuning.Tier switch { HardwareTier.Low => 0.75, HardwareTier.High => 1.25, _ => 1.0 })
            : 0f;

    private (Point3D Eye, float Switch) CurrentDetailView()
    {
        Point3D eye = CurrentCamera is ProjectionCamera camera ? camera.Position : GetBuildPriorityCameraPosition();
        int width = Volatile.Read(ref _rendererPixelWidth);
        // Before the first frame assume a wide window: too much detail, never too little.
        return (eye, FarSwitchDistance(width > 1 ? width : 3840));
    }

    private bool IsFarOnlyNow(RenderChunkKey key) => StreamingPolicy.IsFarOnly(key.X, key.Y, key.Z,
        _detailView.Eye.X, _detailView.Eye.Y, _detailView.Eye.Z,
        _detailView.Lead.X, _detailView.Lead.Y, _detailView.Lead.Z, _detailView.Switch);

    /// <summary>A far-only chunk that waits for its full build; its little memory does not count as room.</summary>
    private bool AwaitsFullDetail(RenderChunkKey key) =>
        _farOnlyChunks.Contains(key) && !_chunkMeshesKnown.Contains(key);

    /// <summary>More than DraftBurst wanted chunks currently have no visual representation.</summary>
    private bool HasManyHoles(Func<RenderChunkKey, bool> wanted)
    {
        if (_detailView.Switch <= 0) return false;
        int holes = 0;
        foreach (RenderChunkKey key in _cachedRenderChunkKeys)
        {
            if (!wanted(key) || _chunkMeshesKnown.Contains(key) || _chunkBuildCancellations.ContainsKey(key) ||
                _farOnlyChunks.Contains(key) || _chunkMeshesStale.Contains(key) ||
                StreamingPolicy.IsHidden(key.X, key.Z, _streamingFocus)) continue;
            if (++holes > StreamingPolicy.DraftBurst) return true;
        }
        return false;
    }


    /// <summary>
    /// Sends far-only chunks that are about to be seen as chunks back to streaming. Their far
    /// data stays on screen until the full build arrives.
    /// </summary>
    private void UpdateChunkDetail(StreamingFocus focus)
    {
        var (eye, switchDistance) = CurrentDetailView();
        var lead = new Vector3D(focus.AheadX - focus.X, focus.AheadY - focus.Y, focus.AheadZ - focus.Z);
        if (switchDistance != _detailView.Switch || (eye - _detailView.Eye).LengthSquared >= 16 ||
            (lead - _detailView.Lead).LengthSquared >= 16)
        {
            _detailView = (eye, lead, switchDistance);
            foreach (RenderChunkKey key in _farOnlyChunks)
                if (_chunkMeshesKnown.Contains(key) && !IsFarOnlyNow(key))
                    _awaitingUpgrade.Add(key);
        }
        if (_awaitingUpgrade.Count == 0) return;

        // Normally only the builds in flight wait here, so this is cheap on every pass.
        _farOnlyUpgradeBuffer.Clear();
        foreach (RenderChunkKey key in _awaitingUpgrade)
            if (!_chunkBuildCancellations.ContainsKey(key))
                _farOnlyUpgradeBuffer.Add(key);
        foreach (RenderChunkKey key in _farOnlyUpgradeBuffer)
        {
            _awaitingUpgrade.Remove(key);
            if (!_farOnlyChunks.Contains(key) || !_chunkMeshesKnown.Contains(key) || IsFarOnlyNow(key)) continue;
            _meshCache.Remove(CacheKey(key));
            _chunkMeshesKnown.Remove(key);
            _chunkMeshesStale.Add(key);
            _chunkBuildQueueDirty = true;
        }
    }

    /// <summary>Called for each published frame: an orbiting or zooming camera moves no streaming anchor.</summary>
    private void NoteDetailView()
    {
        var (eye, switchDistance) = CurrentDetailView();
        if (switchDistance != _detailView.Switch || (eye - _detailView.Eye).LengthSquared >= 64)
            UpdateChunkVisibility();
    }

    private readonly int[] _shadedColumnScratch = new int[RenderChunkSize * RenderChunkSize];

    /// <summary>
    /// True when a block covers air in the chunk or just above it, so its light differs from
    /// the open sky's. Cheap: cells per column against the column's highest block.
    /// </summary>
    private bool HasShadedCells(RenderChunkKey key, IEnumerable<RleVoxelSpan> spans)
    {
        int[] solid = _shadedColumnScratch;
        Array.Clear(solid);
        int originX = key.X * RenderChunkSize, originY = key.Y * RenderChunkSize, originZ = key.Z * RenderChunkSize;
        foreach (RleVoxelSpan span in spans)
            solid[span.X - originX + RenderChunkSize * (span.Z - originZ)] += span.Length;
        for (int z = 0; z < RenderChunkSize; z++)
        for (int x = 0; x < RenderChunkSize; x++)
        {
            int highest = _voxels.GetSurfaceHeight(originX + x, originZ + z, WorldHeight);
            if (solid[x + RenderChunkSize * z] < Math.Min(RenderChunkSize, highest - originY + 1)) return true;
            if (highest > originY + RenderChunkSize &&
                !_voxels.ContainsKey(new Cell(originX + x, originY + RenderChunkSize, originZ + z))) return true;
        }
        return false;
    }

    /// <summary>The far data of a chunk as a full build would make it, without mesh, light or ray volume.</summary>
    private static IndexedChunkMesh BuildFarOnlyMesh(
        RenderChunkKey key, BlockCellSnapshot[] cells,
        IReadOnlyDictionary<string, BakedCustomShapeSnapshot> customShapes, SmallBlockSnapshot[] smallCells,
        IReadOnlyList<MicroVoxelRegionDescriptor> compressedRegions,
        IReadOnlyDictionary<string, int> layerBases, IReadOnlyDictionary<ushort, int> materialLayerBases,
        CancellationToken token)
    {
        var far = new FarChunkBuilder();
        // Plain cubes only, no neighbours: enough to skip microvoxels buried in this chunk.
        var occupancy = new byte[18 * 18 * 18];
        foreach (BlockCellSnapshot entry in cells)
        {
            if (!layerBases.TryGetValue(entry.BlockId, out int layerBase)) continue;
            int x = entry.Cell.X - key.X * RenderChunkSize;
            int y = entry.Cell.Y - key.Y * RenderChunkSize;
            int z = entry.Cell.Z - key.Z * RenderChunkSize;
            if (!customShapes.TryGetValue(entry.BlockId, out BakedCustomShapeSnapshot definition))
            {
                far.SetCube(x, y, z, (ushort)(layerBase + 1));
                occupancy[x + 1 + 18 * (y + 1 + 18 * (z + 1))] = 1;
                continue;
            }
            int[]? materialLayers = null;
            if (definition.MaterialIds is { } ids)
            {
                materialLayers = new int[ids.Length];
                for (int i = 0; i < ids.Length; i++)
                    materialLayers[i] = layerBases.TryGetValue(ids[i], out int color) ? color : layerBase;
            }
            int farLayer = layerBases.TryGetValue(entry.BlockId + FarShapePicture.IdSuffix, out int picture) ? picture : -1;
            RayShapeCache.For(definition.Occupancy, definition.Materials, layerBase, materialLayers, farLayer)
                ?.AddTo(far, x, y, z);
        }

        var assembler = new RayChunkAssembler();
        AddMicroVoxels(assembler, key, smallCells, compressedRegions, layerBases, materialLayerBases, occupancy, token);
        assembler.Collapse((x, y, z) => IsChunkOccupied(occupancy, x, y, z));
        assembler.AddTo(far);
        FarChunk farChunk = far.Build();

        ushort connectivity = ChunkVisibilityGraph.AllConnected;
        if (cells.Length > 0 && farChunk.Cells is { } cubes)
        {
            var opaque = new bool[cubes.Length];
            for (int i = 0; i < cubes.Length; i++) opaque[i] = cubes[i] != 0;
            connectivity = ChunkVisibilityGraph.ComputeConnectivity(opaque);
        }
        // Far-only chunks used to upload no geometry at all. A region mesh is built
        // asynchronously, so the gap between accepting this chunk and uploading that
        // region could expose an empty region. Keep a temporary level-1 chunk mesh until
        // the merged mesh is uploaded and its cross-fade completes.
        PackedVoxelVertex[] fallback = farChunk.IsEmpty
            ? Array.Empty<PackedVoxelVertex>()
            : FarRegionMesher.BuildChunkFallback(farChunk, key.X, key.Y, key.Z, token);
        return new IndexedChunkMesh(fallback, fallback.Length / 4)
        {
            FarOnly = true, Far = farChunk.IsEmpty ? null : farChunk, Connectivity = connectivity
        };
    }
}
