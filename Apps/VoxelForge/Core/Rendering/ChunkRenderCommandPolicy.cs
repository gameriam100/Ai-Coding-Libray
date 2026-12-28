namespace VoxelForge.Native;

internal static class ChunkRenderCommandPolicy
{
    public static void SetMesh<TKey, TMesh>(
        IDictionary<TKey, TMesh> pendingUploads,
        ISet<TKey> pendingRemovals,
        TKey key,
        TMesh mesh)
        where TKey : notnull
        where TMesh : notnull
    {
        ArgumentNullException.ThrowIfNull(pendingUploads);
        ArgumentNullException.ThrowIfNull(pendingRemovals);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(mesh);
        pendingRemovals.Remove(key);
        pendingUploads[key] = mesh;
    }

    public static bool Remove<TKey, TMesh>(
        IDictionary<TKey, TMesh> pendingUploads,
        ISet<TKey> pendingRemovals,
        TKey key)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pendingUploads);
        ArgumentNullException.ThrowIfNull(pendingRemovals);
        ArgumentNullException.ThrowIfNull(key);
        pendingUploads.Remove(key);
        return pendingRemovals.Add(key);
    }

    public static bool CancelUpload<TKey, TMesh>(
        IDictionary<TKey, TMesh> pendingUploads,
        TKey key)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pendingUploads);
        ArgumentNullException.ThrowIfNull(key);
        return pendingUploads.Remove(key);
    }

    public static void Clear<TKey, TMesh>(
        IDictionary<TKey, TMesh> pendingUploads,
        ISet<TKey> pendingRemovals)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pendingUploads);
        ArgumentNullException.ThrowIfNull(pendingRemovals);
        pendingUploads.Clear();
        pendingRemovals.Clear();
    }
}
