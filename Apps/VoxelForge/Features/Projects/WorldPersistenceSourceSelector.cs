namespace VoxelForge.Native;

internal enum WorldPersistenceSource
{
    None,
    AutosaveManifest,
    BinarySnapshot
}

internal static class WorldPersistenceSourceSelector
{
    internal static WorldPersistenceSource Select(
        bool hasWorldSnapshot,
        DateTime worldSnapshotWriteUtc,
        bool hasAutosave,
        DateTime autosaveWriteUtc)
    {
        if (hasWorldSnapshot && (!hasAutosave || worldSnapshotWriteUtc > autosaveWriteUtc))
            return WorldPersistenceSource.BinarySnapshot;

        return hasAutosave
            ? WorldPersistenceSource.AutosaveManifest
            : WorldPersistenceSource.None;
    }
}
