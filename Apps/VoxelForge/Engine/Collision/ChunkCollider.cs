using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Collision;

public sealed class ChunkCollider
{
    private readonly ulong[] _solid = new ulong[WorldCoordinates.VoxelsPerChunk / 64];

    public ChunkCollider(VoxelChunkSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ReadOnlySpan<VoxelCell> cells = snapshot.Cells.Span;
        for (int index = 0; index < cells.Length; index++)
            if (cells[index].IsOccupied)
                _solid[index >> 6] |= 1UL << (index & 63);
    }

    public bool IsSolid(int index) => (_solid[index >> 6] & (1UL << (index & 63))) != 0;
}