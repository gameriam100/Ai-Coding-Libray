using OpenTK.Graphics.OpenGL4;

namespace VoxelForge.Native;

/// <summary>GPU allocations owned by one far LOD of one chunk.</summary>
internal sealed partial class VoxelOpenGlRenderer
{
    private sealed class FarMesh
    {
        public long BuiltRevision = -1;
        public bool HasMesh;
        public int Offset, Capacity, VertexCount;
        public long RefusedRevision = -1, RefusedAtCapacityEpoch;
    }

    private readonly Dictionary<(int X, int Y, int Z), FarChunk> _farChunks = new();
    private int _lastFarRegionDrawCount;
    public int LastFarRegionDrawCount => Volatile.Read(ref _lastFarRegionDrawCount);

    /// <summary>Updates only the owning chunk's immutable far snapshot and revision.</summary>
    private void SetFarChunk((int X, int Y, int Z) key, FarChunk? chunk)
    {
        if (chunk is null || chunk.IsEmpty)
        {
            _farChunks.Remove(key);
            FreeFarChunkLod(key);
            return;
        }

        bool same = _farChunks.TryGetValue(key, out FarChunk? previous) && previous.Same(chunk);
        _farChunks[key] = chunk;
        if (!same && _farChunkLods.TryGetValue(key, out FarChunkLod? state))
            state.Revision++;
    }

    private void FreeFarMesh(FarMesh mesh, bool forget = false)
    {
        if (mesh.Capacity > 0)
        {
            _chunkVertexRanges.Free(mesh.Offset, mesh.Capacity);
            _vertexFrees++;
        }
        mesh.Capacity = mesh.VertexCount = 0;
        mesh.HasMesh = false;
        if (forget) mesh.BuiltRevision = -1;
    }

    /// <summary>Releases all far LOD allocations when a world is cleared.</summary>
    private void ClearFarRegions()
    {
        _farChunks.Clear();
        ClearFarChunkLods();
    }
}
