namespace VoxelForge.Native;

internal enum VoxelResolution : byte
{
    WholeBlock = 1,
    MicroVoxel = 16
}

internal readonly record struct VoxelRegionKey(VoxelResolution Resolution, int X, int Y, int Z);

internal readonly record struct VoxelRegionSnapshot<T>(
    VoxelRegionKey Region,
    long Version,
    IReadOnlyList<T> Items);

internal interface IVoxelMaterialLookup<TCoordinate>
{
    bool TryGetMaterial(TCoordinate coordinate, out ushort materialId);
    bool IsOccupied(TCoordinate coordinate);
}

/// <summary>
/// Shared versioned dirty-region bookkeeping. Storage backends retain their own
/// region dimensions and payload formats; only identity/version semantics are shared.
/// </summary>
internal sealed class VoxelRegionChangeTracker
{
    private readonly Dictionary<VoxelRegionKey, long> _versions = new();

    public int DirtyRegionCount => _versions.Count;

    public void MarkDirty(VoxelRegionKey region)
    {
        _versions.TryGetValue(region, out long version);
        _versions[region] = checked(version + 1);
    }

    public bool IsDirty(VoxelRegionKey region) => _versions.ContainsKey(region);

    public long GetVersion(VoxelRegionKey region) =>
        _versions.TryGetValue(region, out long version) ? version : 0;

    public IReadOnlyList<VoxelRegionKey> GetDirtyRegions() => _versions.Keys.ToArray();

    public bool Acknowledge(VoxelRegionKey region, long capturedVersion)
    {
        if (!_versions.TryGetValue(region, out long currentVersion) || currentVersion != capturedVersion)
            return false;
        _versions.Remove(region);
        return true;
    }

    public void AcknowledgeAll() => _versions.Clear();

    public VoxelRegionChangeTracker Clone()
    {
        var clone = new VoxelRegionChangeTracker();
        foreach (KeyValuePair<VoxelRegionKey, long> entry in _versions)
            clone._versions.Add(entry.Key, entry.Value);
        return clone;
    }

    public void CopyFrom(VoxelRegionChangeTracker source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ReferenceEquals(this, source)) return;
        _versions.Clear();
        foreach (KeyValuePair<VoxelRegionKey, long> entry in source._versions)
            _versions.Add(entry.Key, entry.Value);
    }
}
