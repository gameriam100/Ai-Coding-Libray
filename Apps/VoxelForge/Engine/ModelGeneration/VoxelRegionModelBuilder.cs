using VoxelForge.Engine.Meshing;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.ModelGeneration;

public sealed class VoxelRegionModelBuilder : IRegionModelBuilder
{
    public RegionModelGeometry Build(WorldRegionSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        IEnumerable<VoxelChunkSnapshot> allChunks = snapshot.Chunks.Concat(snapshot.BoundaryChunks);
        if (allChunks.Any(chunk => chunk.CustomShapes.Count != 0))
            throw new NotSupportedException("Far model generation for custom 3D shapes has not been implemented yet.");
        if (allChunks.Any(chunk => chunk.MicroVoxelRegions.Count != 0))
            throw new NotSupportedException("Far model generation for microvoxel regions has not been implemented yet.");

        int regionChunkX = checked(snapshot.Coordinate.X * WorldRegionCoordinate.ChunksPerEdge);
        int regionChunkY = checked(snapshot.Coordinate.Y * WorldRegionCoordinate.ChunksPerEdge);
        int regionChunkZ = checked(snapshot.Coordinate.Z * WorldRegionCoordinate.ChunksPerEdge);
        var chunks = allChunks.ToDictionary(chunk => chunk.Coordinate);

        var mesh = new MeshAccumulator();

        foreach (VoxelChunkSnapshot chunk in snapshot.Chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int originX = checked((chunk.Coordinate.X - regionChunkX) * WorldCoordinates.ChunkEdge);
            int originY = checked((chunk.Coordinate.Y - regionChunkY) * WorldCoordinates.ChunkEdge);
            int originZ = checked((chunk.Coordinate.Z - regionChunkZ) * WorldCoordinates.ChunkEdge);

            for (int y = 0; y < WorldCoordinates.ChunkEdge; y++)
            for (int z = 0; z < WorldCoordinates.ChunkEdge; z++)
            for (int x = 0; x < WorldCoordinates.ChunkEdge; x++)
            {
                VoxelCell cell = chunk.GetCell(x, y, z);
                if (!cell.IsOccupied)
                    continue;
                if (cell.Kind != VoxelCellKind.Solid)
                    throw new NotSupportedException($"Far model generation does not support voxel cell kind {cell.Kind}.");

                int localX = originX + x;
                int localY = originY + y;
                int localZ = originZ + z;

                foreach (VoxelFace face in MeshAccumulator.Faces)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    VoxelCell neighbor = GetCell(
                        chunks,
                        regionChunkX,
                        regionChunkY,
                        regionChunkZ,
                        localX + face.OffsetX,
                        localY + face.OffsetY,
                        localZ + face.OffsetZ);

                    if (neighbor.IsOccupied)
                        continue;

                    mesh.Add(face, localX, localY, localZ, cell.MaterialId);
                }
            }
        }

        return mesh.ToGeometry();
    }

    private static VoxelCell GetCell(
        Dictionary<ChunkCoordinate, VoxelChunkSnapshot> chunks,
        int regionChunkX,
        int regionChunkY,
        int regionChunkZ,
        int localX,
        int localY,
        int localZ)
    {
        int chunkX = regionChunkX + WorldCoordinates.FloorDiv(localX, WorldCoordinates.ChunkEdge);
        int chunkY = regionChunkY + WorldCoordinates.FloorDiv(localY, WorldCoordinates.ChunkEdge);
        int chunkZ = regionChunkZ + WorldCoordinates.FloorDiv(localZ, WorldCoordinates.ChunkEdge);
        var coordinate = new ChunkCoordinate(chunkX, chunkY, chunkZ);
        if (!chunks.TryGetValue(coordinate, out VoxelChunkSnapshot? snapshot))
            return VoxelCell.Empty;

        return snapshot.GetCell(
            WorldCoordinates.FloorMod(localX, WorldCoordinates.ChunkEdge),
            WorldCoordinates.FloorMod(localY, WorldCoordinates.ChunkEdge),
            WorldCoordinates.FloorMod(localZ, WorldCoordinates.ChunkEdge));
    }
}