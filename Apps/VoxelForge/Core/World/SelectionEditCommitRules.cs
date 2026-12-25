namespace VoxelForge.Native;

/// <summary>
/// Determines whether a selection Fill/Clear operation changed persistent world
/// state. Render dirtiness alone is insufficient because compressed descriptors
/// can be removed outside the currently resident camera window.
/// </summary>
internal static class SelectionEditCommitRules
{
    public static bool HasChanges(
        int dirtyChunkCount,
        long removedMicroCells,
        long customShapePlacedCount)
    {
        if (dirtyChunkCount < 0)
            throw new ArgumentOutOfRangeException(nameof(dirtyChunkCount));
        if (removedMicroCells < 0)
            throw new ArgumentOutOfRangeException(nameof(removedMicroCells));
        if (customShapePlacedCount < 0)
            throw new ArgumentOutOfRangeException(nameof(customShapePlacedCount));

        return dirtyChunkCount != 0 ||
            removedMicroCells != 0 ||
            customShapePlacedCount != 0;
    }
}
