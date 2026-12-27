namespace VoxelForge.Native;

/// <param name="Optional">An extra that is simply left out when the atlas is full.</param>
internal readonly record struct AtlasBlockTextures(
    string Id, string? FallbackId, byte[] Top, byte[] Bottom, byte[] Side, bool Optional = false);

/// <summary>
/// Places each block's [top, bottom, side] triple in the atlas. Identical triples share
/// one slot and a slot keeps its position, so adding a block only adds its own layers.
/// </summary>
internal sealed class AtlasLayoutRegistry
{
    public const int LayersPerSlot = 3;
    private sealed class Slot { public string Key = ""; public byte[][] Layers = Array.Empty<byte[]>(); }

    private readonly List<Slot> _slots = new();
    private Dictionary<string, int> _slotById = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string> _hashes = new();

    public int LayerCount => _slots.Count * LayersPerSlot;

    /// <summary>
    /// Creates an independent layout snapshot. Slot contents are copied, while immutable
    /// pixel arrays are shared until Update replaces a slot in the clone.
    /// </summary>
    public AtlasLayoutRegistry Clone()
    {
        var clone = new AtlasLayoutRegistry
        {
            _slotById = new Dictionary<string, int>(_slotById, StringComparer.OrdinalIgnoreCase)
        };
        foreach (Slot slot in _slots)
            clone._slots.Add(new Slot { Key = slot.Key, Layers = slot.Layers });
        return clone;
    }

    /// <summary>Every layer in atlas order.</summary>
    public List<byte[]> Layers()
    {
        var layers = new List<byte[]>(LayerCount);
        foreach (Slot slot in _slots) layers.AddRange(slot.Layers);
        return layers;
    }

    /// <summary>
    /// Fills <paramref name="layerBases"/> for the given blocks. When the atlas is full a block
    /// uses its fallback's layers. True when an already placed block moved or a far picture
    /// lost its slot, which means meshes built with the old bases are stale.
    /// </summary>
    public bool Update(IReadOnlyList<AtlasBlockTextures> blocks, int maxLayers,
        Dictionary<string, int> layerBases)
    {
        var keys = new string[blocks.Count];
        var wanted = new Dictionary<int, string?>(); // slot -> the one key all its users want
        for (int i = 0; i < blocks.Count; i++)
        {
            AtlasBlockTextures b = blocks[i];
            keys[i] = Hash(b.Top) + Hash(b.Bottom) + Hash(b.Side);
            if (_slotById.TryGetValue(b.Id, out int s))
                wanted[s] = !wanted.TryGetValue(s, out string? other) || other == keys[i] ? keys[i] : null;
        }

        var slotByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int s = 0; s < _slots.Count; s++)
            if (wanted.ContainsKey(s)) slotByKey.TryAdd(_slots[s].Key, s);

        // An edited texture overwrites its slot in place when nobody else needs the old one.
        for (int i = 0; i < blocks.Count; i++)
        {
            if (!_slotById.TryGetValue(blocks[i].Id, out int s) || _slots[s].Key == keys[i]) continue;
            if (wanted[s] != keys[i] || slotByKey.ContainsKey(keys[i])) continue;
            slotByKey.Remove(_slots[s].Key);
            Fill(_slots[s], keys[i], blocks[i]);
            slotByKey.Add(keys[i], s);
        }

        var next = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<int>(slotByKey.Values);
        var fallbacks = new List<AtlasBlockTextures>();
        bool moved = false;
        int free = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            AtlasBlockTextures b = blocks[i];
            bool placed = _slotById.TryGetValue(b.Id, out int previous);
            if (!slotByKey.TryGetValue(keys[i], out int slot))
            {
                while (free < _slots.Count && used.Contains(free)) free++;
                if (free < _slots.Count) slot = free;
                else if ((_slots.Count + 1) * LayersPerSlot <= maxLayers)
                {
                    slot = _slots.Count;
                    _slots.Add(new Slot());
                }
                else
                {
                    fallbacks.Add(b);
                    continue;
                }
                Fill(_slots[slot], keys[i], b);
                slotByKey.Add(keys[i], slot);
                used.Add(slot);
            }
            moved |= placed && previous != slot;
            next[b.Id] = slot;
        }

        // A dropped far picture frees its layers, but built far meshes still point at them.
        foreach (string id in _slotById.Keys)
            moved |= id.EndsWith(FarShapePicture.IdSuffix, StringComparison.OrdinalIgnoreCase) && !next.ContainsKey(id);

        _slotById = next;
        layerBases.Clear();
        foreach (var pair in next) layerBases[pair.Key] = pair.Value * LayersPerSlot;
        foreach (AtlasBlockTextures b in fallbacks)
            if (!b.Optional) layerBases[b.Id] = b.FallbackId is not null && next.TryGetValue(b.FallbackId, out int s)
                ? s * LayersPerSlot : 0;
        return moved;
    }

    private static void Fill(Slot slot, string key, in AtlasBlockTextures b)
    {
        slot.Key = key;
        slot.Layers = new[] { b.Top, b.Bottom, b.Side };
    }

    private string Hash(byte[] layer) => _hashes.GetValue(layer,
        static bytes => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
}
