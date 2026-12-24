namespace VoxelForge.Native;

internal enum WorldPersistenceSource
{
    None,
    Autosave,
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
            ? WorldPersistenceSource.Autosave
            : WorldPersistenceSource.None;
    }
}
