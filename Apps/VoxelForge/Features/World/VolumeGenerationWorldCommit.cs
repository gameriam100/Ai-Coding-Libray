using System.IO;
namespace VoxelForge.Native;

public partial class MainWindow
{
    /// <summary>
    /// Opens the dispatcher-owned world commit scope consumed by the Generate UI.
    /// Multiple immutable worker batches become one undo entry and one atomic
    /// autosave-manifest publication. Cancellation retains completed batches as
    /// one undoable partial generation.
    /// </summary>
    private VolumeGenerationCommitScope BeginVolumeGenerationCommit(VolumeGenerationLease lease)
    {
        Dispatcher.VerifyAccess();
        return new VolumeGenerationCommitScope(
            lease,
            BeginAutosaveBatch,
            EndAutosaveBatch,
            PushUndo,
            batch =>
            {
                Dispatcher.VerifyAccess();
                var additions = new List<MicroVoxelRegionDescriptor>(batch.Regions.Count + batch.Pages.Count);
                additions.AddRange(batch.Regions);

                foreach (VolumeGenerationPage page in batch.Pages)
                {
                    if (page.OccupiedCount == 0) continue;
                    MicroVoxelRegionBounds bounds = GetGeneratedPageBounds(page.PageX, page.PageY, page.PageZ);
                    var descriptor = MicroVoxelRegionDescriptor.Repeated(
                        bounds,
                        bounds.MinX, bounds.MinY, bounds.MinZ,
                        page.Occupancy.Span, page.Materials.Span);
                    if (descriptor.CountOccupied(bounds) != page.OccupiedCount)
                        throw new InvalidDataException("A generated page's occupancy count does not match its immutable payload.");
                    additions.Add(descriptor);
                }

                if (additions.Count == 0) return;
                // Storage validates the entire incoming set and its overlap with
                // materialized pages before publishing any descriptor.
                _smallVoxels.AddCompressedRegions(additions);
                // Mark the world dirty immediately after the atomic storage swap.
                // If a later render refresh fails, closing this transaction still
                // writes the committed page data into the autosave manifest.
                ScheduleAutosave();
                RefreshChunksForCompressedMicroRegions(
                    additions.Select(descriptor => descriptor.Bounds),
                    immediateBuild: true);
            });
    }

    private static MicroVoxelRegionBounds GetGeneratedPageBounds(int pageX, int pageY, int pageZ)
    {
        const int edge = MicroVoxelRegionStore.PageEdge;
        long minX = (long)pageX * edge;
        long minY = (long)pageY * edge;
        long minZ = (long)pageZ * edge;
        if (minX < int.MinValue || minY < int.MinValue || minZ < int.MinValue ||
            minX > int.MaxValue || minY > int.MaxValue || minZ > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(pageX), "A generated page is outside the signed microvoxel domain.");

        return new MicroVoxelRegionBounds(
            (int)minX, (int)minY, (int)minZ,
            (int)Math.Min(int.MaxValue, minX + edge - 1L),
            (int)Math.Min(int.MaxValue, minY + edge - 1L),
            (int)Math.Min(int.MaxValue, minZ + edge - 1L));
    }
}
