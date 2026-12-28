using VoxelForge.Engine.ModelGeneration;

namespace VoxelForge.Engine.Meshing;

internal readonly record struct VoxelFace(int OffsetX, int OffsetY, int OffsetZ, float[] Corners);

internal sealed class MeshAccumulator
{
    internal static readonly VoxelFace[] Faces =
    [
        new(1, 0, 0, [1,0,0, 1,1,0, 1,1,1, 1,0,1]),
        new(-1, 0, 0, [0,0,1, 0,1,1, 0,1,0, 0,0,0]),
        new(0, 1, 0, [0,1,0, 0,1,1, 1,1,1, 1,1,0]),
        new(0, -1, 0, [0,0,1, 0,0,0, 1,0,0, 1,0,1]),
        new(0, 0, 1, [1,0,1, 1,1,1, 0,1,1, 0,0,1]),
        new(0, 0, -1, [0,0,0, 0,1,0, 1,1,0, 1,0,0])
    ];

    private static readonly float[] FaceUvs = [0, 0, 0, 1, 1, 1, 1, 0];

    private readonly List<float> _positions = [];
    private readonly List<float> _normals = [];
    private readonly List<float> _uvs = [];
    private readonly List<uint> _indices = [];
    private readonly List<ushort> _materials = [];

    internal void Add(in VoxelFace face, int x, int y, int z, ushort materialId)
    {
        uint first = checked((uint)(_positions.Count / 3));
        for (int vertex = 0; vertex < 4; vertex++)
        {
            int offset = vertex * 3;
            _positions.Add(x + face.Corners[offset]);
            _positions.Add(y + face.Corners[offset + 1]);
            _positions.Add(z + face.Corners[offset + 2]);
            _normals.Add(face.OffsetX);
            _normals.Add(face.OffsetY);
            _normals.Add(face.OffsetZ);
            _uvs.Add(FaceUvs[vertex * 2]);
            _uvs.Add(FaceUvs[vertex * 2 + 1]);
        }

        _indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        _materials.Add(materialId);
        _materials.Add(materialId);
    }

    internal RegionModelGeometry ToGeometry() => _indices.Count == 0
        ? RegionModelGeometry.Empty
        : new RegionModelGeometry(
            _positions.ToArray(),
            _normals.ToArray(),
            _uvs.ToArray(),
            _indices.ToArray(),
            _materials.ToArray());
}