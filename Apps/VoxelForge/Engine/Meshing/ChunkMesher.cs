using VoxelForge.Engine.ModelGeneration;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Meshing;

public static class ChunkMesher
{
    public static RegionModelGeometry Build(ChunkMeshingSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        VoxelChunkSnapshot center = snapshot.Center;
        if (center.CustomShapes.Count != 0 || center.MicroVoxelRegions.Count != 0)
            throw new NotSupportedException("Near meshing does not support custom shapes or microvoxels yet.");

        var chunks = snapshot.Neighborhood.ToDictionary(chunk => chunk.Coordinate);
        var mesh = new MeshAccumulator();

        for (int y = 0; y < WorldCoordinates.ChunkEdge; y++)
        for (int z = 0; z < WorldCoordinates.ChunkEdge; z++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < WorldCoordinates.ChunkEdge; x++)
            {
                VoxelCell cell = center.GetCell(x, y, z);
                if (!cell.IsOccupied)
                    continue;

                foreach (VoxelFace face in MeshAccumulator.Faces)
                    if (!IsOccupied(chunks, center.Coordinate, x + face.OffsetX, y + face.OffsetY, z + face.OffsetZ))
                        mesh.Add(face, x, y, z, cell.MaterialId);
            }
        }

        return mesh.ToGeometry();
    }

    private static bool IsOccupied(
        Dictionary<ChunkCoordinate, VoxelChunkSnapshot> chunks,
        ChunkCoordinate center,
        int x,
        int y,
        int z)
    {
        VoxelChunkAddress address = WorldCoordinates.GetChunkAddress(x, y, z);
        var coordinate = new ChunkCoordinate(
            center.X + address.Chunk.X,
            center.Y + address.Chunk.Y,
            center.Z + address.Chunk.Z);
        return chunks.TryGetValue(coordinate, out VoxelChunkSnapshot? chunk) &&
            chunk.GetCell(address.LocalX, address.LocalY, address.LocalZ).IsOccupied;
    }
}