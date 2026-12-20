namespace VoxelForge.Native;

internal static class PackedVoxelVertexDiagnostics
{
    public static void RunAll()
    {
        VerifyPackedStride();
        VerifyRegionOffsetsAcrossNegativeAndPositiveChunks();
        VerifyPackingAppliesRegionOffset();
        VerifyCancellationIsRespected();
    }

    private static void VerifyPackedStride()
    {
        if (System.Runtime.InteropServices.Marshal.SizeOf<PackedVoxelVertex>() != PackedVoxelVertexBuilder.Stride ||
            PackedVoxelVertexBuilder.Stride != 16)
            throw new InvalidOperationException("Packed voxel vertex must use an exact 16-byte stride.");
    }

    private static void VerifyRegionOffsetsAcrossNegativeAndPositiveChunks()
    {
        int[] coordinates = [-4, -3, -2, -1, 0, 1, 2, 3, 4];
        int[] expected = [0, 16, 0, 16, 0, 16, 0, 16, 0];
        for (int i = 0; i < coordinates.Length; i++)
        {
            if (PackedVoxelVertexBuilder.GetRegionLocalOffset(coordinates[i]) != expected[i])
                throw new InvalidOperationException("Negative or positive chunk region offset is incorrect.");
        }
    }

    private static void VerifyPackingAppliesRegionOffset()
    {
        float[] source =
        [
            1f, 2f, 3f, 0f, 1f, 0f, 4f, 5f, 7f, 0.75f, 0.5f
        ];
        PackedVoxelVertex[] packed = PackedVoxelVertexBuilder.Build(source, 16, 0, 16);
        if (packed.Length != 1)
            throw new InvalidOperationException("Packed vertex count is incorrect.");
        PackedVoxelVertex vertex = packed[0];

        if (Math.Abs(PackedVoxelVertexBuilder.DecodePosition(vertex.X) - 17f) > 0.001f ||
            Math.Abs(PackedVoxelVertexBuilder.DecodePosition(vertex.Y) - 2f) > 0.001f ||
            Math.Abs(PackedVoxelVertexBuilder.DecodePosition(vertex.Z) - 19f) > 0.001f)
            throw new InvalidOperationException("Region-local vertex position is incorrect.");
        if (vertex.Normal != 0 || vertex.Layer != 7 ||
            Math.Abs(PackedVoxelVertexBuilder.DecodeUv(vertex.U) - 4f) > 0.001f ||
            Math.Abs(PackedVoxelVertexBuilder.DecodeUv(vertex.V) - 5f) > 0.001f)
            throw new InvalidOperationException("Packed voxel face or texture attributes changed.");
        if (Math.Abs(PackedVoxelVertexBuilder.DecodeNormalized8(vertex.AmbientOcclusion) - 0.75f) > 0.01f ||
            Math.Abs(PackedVoxelVertexBuilder.DecodeNormalized8(vertex.Sunlight) - 0.5f) > 0.01f)
            throw new InvalidOperationException("Packed lighting values changed.");
    }

    private static void VerifyCancellationIsRespected()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        bool cancelled = false;
        try
        {
            PackedVoxelVertexBuilder.Build(new float[11], 0, 0, 0, source.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        if (!cancelled)
            throw new InvalidOperationException("Packed vertex generation ignored cancellation.");
    }
}
