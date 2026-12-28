using VoxelForge.Engine.World;

namespace VoxelForge.Engine.ModelGeneration;

public sealed class VoxelRegionModelBuilder : IRegionModelBuilder
{
    private readonly record struct Face(
        int OffsetX,
        int OffsetY,
        int OffsetZ,
        float NormalX,
        float NormalY,
        float NormalZ,
        float[] Corners);

    private static readonly Face[] Faces =
    [
        new(1, 0, 0, 1, 0, 0, [1,0,0, 1,1,0, 1,1,1, 1,0,1]),
        new(-1, 0, 0, -1, 0, 0, [0,0,1, 0,1,1, 0,1,0, 0,0,0]),
        new(0, 1, 0, 0, 1, 0, [0,1,0, 0,1,1, 1,1,1, 1,1,0]),
        new(0, -1, 0, 0, -1, 0, [0,0,1, 0,0,0, 1,0,0, 1,0,1]),
        new(0, 0, 1, 0, 0, 1, [1,0,1, 1,1,1, 0,1,1, 0,0,1]),
        new(0, 0, -1, 0, 0, -1, [0,0,0, 0,1,0, 1,1,0, 1,0,0])
    ];

    private static readonly float[] FaceUvs = [0, 0, 0, 1, 1, 1, 1, 0];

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

        var positions = new List<float>();
        var normals = new List<float>();
        var uvs = new List<float>();
        var indices = new List<uint>();
        var materials = new List<ushort>();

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

                foreach (Face face in Faces)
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

                    AddFace(face, localX, localY, localZ, cell.MaterialId,
                        positions, normals, uvs, indices, materials);
                }
            }
        }

        if (indices.Count == 0)
            return RegionModelGeometry.Empty;

        return new RegionModelGeometry(
            positions.ToArray(),
            normals.ToArray(),
            uvs.ToArray(),
            indices.ToArray(),
            materials.ToArray());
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

    private static void AddFace(
        Face face,
        int x,
        int y,
        int z,
        ushort materialId,
        List<float> positions,
        List<float> normals,
        List<float> uvs,
        List<uint> indices,
        List<ushort> materials)
    {
        uint firstVertex = checked((uint)(positions.Count / 3));
        for (int vertex = 0; vertex < 4; vertex++)
        {
            int offset = vertex * 3;
            positions.Add(x + face.Corners[offset]);
            positions.Add(y + face.Corners[offset + 1]);
            positions.Add(z + face.Corners[offset + 2]);
            normals.Add(face.NormalX);
            normals.Add(face.NormalY);
            normals.Add(face.NormalZ);
            uvs.Add(FaceUvs[vertex * 2]);
            uvs.Add(FaceUvs[vertex * 2 + 1]);
        }

        indices.Add(firstVertex);
        indices.Add(firstVertex + 1);
        indices.Add(firstVertex + 2);
        indices.Add(firstVertex);
        indices.Add(firstVertex + 2);
        indices.Add(firstVertex + 3);
        materials.Add(materialId);
        materials.Add(materialId);
    }
}
