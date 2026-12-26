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
    public static RayShapeEntry? For(bool[] occupancy, byte[]? voxelMaterials, int layerBase, int[]? materialLayers)
    {
        if (voxelMaterials is null || materialLayers is null) (voxelMaterials, materialLayers) = (null, null);
        var key = new Key(voxelMaterials, materialLayers is null
            ? layerBase.ToString() : layerBase + ":" + string.Join(',', materialLayers));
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
            return entries[key] = RayShapeEntry.From(layers);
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

    public void Add(int x, int y, int z, RayShapeEntry entry)
    {
        int cell = x + 16 * (y + 16 * z);
        if (_entries.TryGetValue(cell, out RayShapeEntry? present))
        {
            if (ReferenceEquals(present, entry)) return;
            var merged = (ushort[])present.Layers.Clone();
            Overlay(merged, entry.Layers);
            entry = RayShapeEntry.From(merged)!;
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

    /// <param name="isOpaqueCube">Cells the mesh covers completely; rays end there.</param>
    public RayChunkVolume? Build(Func<int, int, int, bool> isOpaqueCube)
    {
        foreach (var (cell, layers) in _loose)
        {
            // Inside an opaque cube nothing can be seen.
            if (!_entries.ContainsKey(cell) && isOpaqueCube(cell & 15, (cell >> 4) & 15, cell >> 8)) continue;
            if (RayShapeEntry.From(layers) is { } entry) Add(cell & 15, (cell >> 4) & 15, cell >> 8, entry);
        }
        _loose.Clear();
        if (_entries.Count == 0) return null;

        var builder = new RayChunkVolume.Builder();
        for (int z = 0; z < 16; z++)
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
            if (isOpaqueCube(x, y, z)) builder.SetStop(x, y, z);
        foreach (var (cell, entry) in _entries)
            builder.SetShape(cell & 15, (cell >> 4) & 15, cell >> 8, entry.Shape, entry.LayerBase);
        return builder.Build();
    }
}
