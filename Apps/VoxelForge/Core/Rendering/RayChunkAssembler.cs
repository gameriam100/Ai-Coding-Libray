using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace VoxelForge.Native;

/// <summary>
/// One ray shape as placed in a cell: the GPU form, the cell's layer base (single-material
/// shapes) and the source layers (base + 1, x + 16*(z + 16*y)) needed to merge cells.
/// </summary>
internal sealed record RayShapeEntry(RayShapeData Shape, ushort LayerBase, ushort[] Layers)
{
    private ushort _dominant;
    private bool _pictured;

    /// <summary>Loose or compressed microvoxels, not a 3D block: lit and textured like 1.6 drew them.</summary>
    public bool Micro { get; init; }

    /// <summary>The atlas layers (base + 1) of the far box: the shape's baked picture,
    /// else its most common material.</summary>
    public ushort Dominant
    {
        get
        {
            if (_dominant != 0) return _dominant;
            var counts = new Dictionary<ushort, int>();
            foreach (ushort layer in Layers)
                if (layer != 0) counts[layer] = counts.GetValueOrDefault(layer) + 1;
            ushort best = 0;
            int bestCount = 0;
            foreach ((ushort layer, int count) in counts)
                if (count > bestCount || (count == bestCount && layer < best)) (best, bestCount) = (layer, count);
            return _dominant = best;
        }
    }

    public void UseFarLayers(ushort layerBasePlusOne) => (_dominant, _pictured) = (layerBasePlusOne, true);

    /// <summary>Puts this shape's bounding box into a block cell of a far chunk.</summary>
    public void AddTo(FarChunkBuilder far, int x, int y, int z) =>
        far.AddBox(x, y, z, Shape.MinX, Shape.MinY, Shape.MinZ, Shape.MaxX, Shape.MaxY, Shape.MaxZ,
            Shape.OccupiedCount, Dominant, FarShapeMask.Of(Layers), Micro,
            _pictured ? null : FarShapeMask.Colors(Layers), FarShapeMask.Fine(Layers));

    public static RayShapeEntry? From(ushort[] layersPlusOne)
    {
        RayShapeData? shape = RayShapeData.FromLayers(layersPlusOne, out ushort layerBase);
        return shape is null ? null : new RayShapeEntry(shape, layerBase, layersPlusOne);
    }
}

/// <summary>Builds each block definition's ray shape once per atlas layout. Thread safe.</summary>
internal static class RayShapeCache
{
    private readonly record struct Key(byte[]? VoxelMaterials, string Layers);
    private static readonly ConditionalWeakTable<bool[], Dictionary<Key, RayShapeEntry?>> Cache = new();

    /// <param name="materialLayers">Layer base per material index, or null for one material.</param>
    /// <param name="farLayerBase">Layer base of the shape's far picture, or -1.</param>
    public static RayShapeEntry? For(bool[] occupancy, byte[]? voxelMaterials, int layerBase, int[]? materialLayers,
        int farLayerBase = -1)
    {
        if (voxelMaterials is null || materialLayers is null) (voxelMaterials, materialLayers) = (null, null);
        var key = new Key(voxelMaterials, materialLayers is null
            ? layerBase.ToString() : layerBase + ":" + string.Join(',', materialLayers) + ":" + farLayerBase);
        Dictionary<Key, RayShapeEntry?> entries = Cache.GetValue(occupancy, static _ => new());
        lock (entries)
        {
            if (entries.TryGetValue(key, out RayShapeEntry? cached)) return cached;
            var layers = new ushort[RayShapeData.VoxelCount];
            for (int i = 0; i < layers.Length; i++)
            {
                if (!occupancy[i]) continue;
                int layer = materialLayers is not null && voxelMaterials![i] < materialLayers.Length
                    ? materialLayers[voxelMaterials[i]] : layerBase;
                layers[i] = checked((ushort)(layer + 1));
            }
            RayShapeEntry? entry = RayShapeEntry.From(layers);
            if (materialLayers is not null && farLayerBase >= 0) entry?.UseFarLayers(checked((ushort)(farLayerBase + 1)));
            return entries[key] = entry;
        }
    }
}

/// <summary>
/// Collects a chunk's ray content. A cell can receive several sources (a custom shape,
/// loose microvoxels, compressed pages); they are merged, later ones on top.
/// </summary>
internal sealed class RayChunkAssembler
{
    private readonly Dictionary<int, RayShapeEntry> _entries = new();
    private readonly Dictionary<int, ushort[]> _loose = new();

    public bool IsEmpty => _entries.Count == 0 && _loose.Count == 0;

    /// <summary>Everything ray traced, for the far chunk. Complete after <see cref="Collapse"/>.</summary>
    public void AddTo(FarChunkBuilder far)
    {
        foreach (var (cell, entry) in _entries)
            entry.AddTo(far, cell & 15, (cell >> 4) & 15, cell >> 8);
    }

    public void Add(int x, int y, int z, RayShapeEntry entry)
    {
        int cell = x + 16 * (y + 16 * z);
        if (_entries.TryGetValue(cell, out RayShapeEntry? present))
        {
            if (ReferenceEquals(present, entry)) return;
            var merged = (ushort[])present.Layers.Clone();
            Overlay(merged, entry.Layers);
            entry = RayShapeEntry.From(merged)! with { Micro = present.Micro && entry.Micro };
        }
        _entries[cell] = entry;
    }

    /// <summary>Microvoxels still being collected: layer base + 1, x + 16*(z + 16*y).</summary>
    public ushort[] Loose(int x, int y, int z)
    {
        int cell = x + 16 * (y + 16 * z);
        if (!_loose.TryGetValue(cell, out ushort[]? layers))
            _loose.Add(cell, layers = new ushort[RayShapeData.VoxelCount]);
        return layers;
    }

    private static void Overlay(ushort[] target, ushort[] source)
    {
        for (int i = 0; i < target.Length; i++)
            if (source[i] != 0) target[i] = source[i];
    }

    /// <summary>Turns the loose microvoxels into shapes.</summary>
    /// <param name="isOpaqueCube">Cells the mesh covers completely.</param>
    public void Collapse(Func<int, int, int, bool> isOpaqueCube)
    {
        foreach (var (cell, layers) in _loose)
        {
            // Inside an opaque cube nothing can be seen.
            if (!_entries.ContainsKey(cell) && isOpaqueCube(cell & 15, (cell >> 4) & 15, cell >> 8)) continue;
            if (RayShapeEntry.From(layers) is { } entry)
                Add(cell & 15, (cell >> 4) & 15, cell >> 8, entry with { Micro = true });
        }
        _loose.Clear();
    }

    /// <param name="isOpaqueCube">Cells the mesh covers completely; rays end there.</param>
    /// <param name="isOpaque">Every cell that blocks sight, also -1..16; see
    /// <see cref="RayChunkVolume.Builder.Build"/>.</param>
    public RayChunkVolume? Build(Func<int, int, int, bool> isOpaqueCube, Func<int, int, int, bool>? isOpaque = null)
    {
        Collapse(isOpaqueCube);
        if (_entries.Count == 0) return null;

        var builder = new RayChunkVolume.Builder();
        for (int z = 0; z < 16; z++)
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
            if (isOpaqueCube(x, y, z)) builder.SetStop(x, y, z);
        foreach (var (cell, entry) in _entries)
            builder.SetShape(cell & 15, (cell >> 4) & 15, cell >> 8, entry.Shape, entry.LayerBase, entry.Micro);
        return builder.Build(isOpaque);
    }
}
