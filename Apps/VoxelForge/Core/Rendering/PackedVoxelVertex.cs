using System.Runtime.InteropServices;

namespace VoxelForge.Native;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct PackedVoxelVertex
{
    public ushort X;
    public ushort Y;
    public ushort Z;
    public byte Normal;
    public byte Reserved;
    public ushort U;
    public ushort V;
    public ushort Layer;
    public byte AmbientOcclusion;
    public byte Sunlight;
}

internal static class PackedVoxelVertexBuilder
{
    public const int Stride = 16;
    public const float RegionSize = 32f;
    /// <summary>Added to the normal index of a face inside a 3D block; it is lit as 1.6 lit it.</summary>
    public const byte InnerFace = 8;
    /// <summary>Marks exterior 3D-block faces that use stable daylight instead of the light volume.</summary>
    /// <summary>Added to exterior 3D-block faces that use stable daylight instead of the light volume.</summary>
    public const byte SimpleLightingFace = 16;
    private const float UvRange = 16f;
    private const int SourceFloatsPerVertex = IndexedChunkMeshBuilder.FloatsPerVertex;

    public static int GetRegionLocalOffset(int chunkCoordinate)
    {
        int region = chunkCoordinate >= 0 ? chunkCoordinate / 2 : (chunkCoordinate - 1) / 2;
        return (chunkCoordinate - region * 2) * 16;
    }

    public static PackedVoxelVertex[] Build(float[] source, int regionOffsetX, int regionOffsetY, int regionOffsetZ,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length % SourceFloatsPerVertex != 0)
            throw new ArgumentException("Vertex data must contain complete voxel vertices.", nameof(source));

        var result = new PackedVoxelVertex[source.Length / SourceFloatsPerVertex];
        for (int i = 0, sourceOffset = 0; i < result.Length; i++, sourceOffset += SourceFloatsPerVertex)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            result[i] = PackVertex(source, sourceOffset, regionOffsetX, regionOffsetY, regionOffsetZ);
        }

        return result;
    }

    public static PackedVoxelVertex PackVertex(float x, float y, float z,
        float normalX, float normalY, float normalZ, float u, float v,
        float layer, float ambientOcclusion, float sunlight,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ, float blockLight = 0f,
        bool inner = false, bool simpleLighting = false)
    {
        return new PackedVoxelVertex
        {
            X = PackNormalized16((x + regionOffsetX) / RegionSize),
            Y = PackNormalized16((y + regionOffsetY) / RegionSize),
            Z = PackNormalized16((z + regionOffsetZ) / RegionSize),
            Normal = (byte)(PackNormal(normalX, normalY, normalZ) +
                (inner ? InnerFace : 0) + (simpleLighting ? SimpleLightingFace : 0)),
            Reserved = PackNormalized8(blockLight),
            U = PackNormalized16(u / UvRange),
            V = PackNormalized16(v / UvRange),
            Layer = PackLayer(layer),
            AmbientOcclusion = PackNormalized8(ambientOcclusion),
            Sunlight = PackNormalized8(sunlight)
        };
    }

    public static PackedVoxelVertex PackVertex(float[] source, int sourceOffset,
        int regionOffsetX, int regionOffsetY, int regionOffsetZ)
    {
        return new PackedVoxelVertex
        {
            X = PackNormalized16((source[sourceOffset] + regionOffsetX) / RegionSize),
            Y = PackNormalized16((source[sourceOffset + 1] + regionOffsetY) / RegionSize),
            Z = PackNormalized16((source[sourceOffset + 2] + regionOffsetZ) / RegionSize),
            Normal = PackNormal(source[sourceOffset + 3], source[sourceOffset + 4], source[sourceOffset + 5]),
            U = PackNormalized16(source[sourceOffset + 6] / UvRange),
            V = PackNormalized16(source[sourceOffset + 7] / UvRange),
            Layer = PackLayer(source[sourceOffset + 8]),
            AmbientOcclusion = PackNormalized8(source[sourceOffset + 9]),
            Sunlight = PackNormalized8(source[sourceOffset + 10])
        };
    }

    public static float DecodePosition(ushort value) => value * (RegionSize / ushort.MaxValue);
    public static float DecodeUv(ushort value) => value * (UvRange / ushort.MaxValue);
    public static float DecodeNormalized8(byte value) => value / 255f;

    private static ushort PackNormalized16(float value)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return (ushort)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * ushort.MaxValue), 0, ushort.MaxValue);
    }

    private static byte PackNormalized8(float value)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * byte.MaxValue), 0, byte.MaxValue);
    }

    private static ushort PackLayer(float value)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return (ushort)Math.Clamp((int)MathF.Round(value), 0, ushort.MaxValue);
    }

    private static byte PackNormal(float x, float y, float z)
    {
        if (y > 0.5f) return 0;
        if (y < -0.5f) return 1;
        if (x > 0.5f) return 2;
        if (x < -0.5f) return 3;
        if (z > 0.5f) return 4;
        if (z < -0.5f) return 5;
        throw new ArgumentException("Voxel faces must use one of the six cardinal normals.");
    }
}
