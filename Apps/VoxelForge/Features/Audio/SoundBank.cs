using System.IO;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace VoxelForge.Native;

/// <summary>Loads the bundled, pre-rendered 48 kHz mono PCM effects once at startup.</summary>
internal static class SoundBank
{
    private static readonly IReadOnlyDictionary<string, float[]> Clips = Load();

    public static int ClipCount => Clips.Count;

    public static float[]? Get(string name) => Clips.GetValueOrDefault(name);

    private static IReadOnlyDictionary<string, float[]> Load()
    {
        var clips = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var assembly = typeof(SoundBank).Assembly;

        foreach (string resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith("SFX.", StringComparison.Ordinal)) continue;
            using Stream? stream = assembly.GetManifestResourceStream(resource);
            if (stream is null || stream.Length < 44 || stream.Length > 16 * 1024 * 1024) continue;

            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            ReadOnlySpan<byte> header = bytes.AsSpan(0, 44);
            if (!header[..4].SequenceEqual("RIFF"u8) ||
                !header.Slice(8, 4).SequenceEqual("WAVE"u8) ||
                !header.Slice(12, 4).SequenceEqual("fmt "u8) ||
                !header.Slice(36, 4).SequenceEqual("data"u8) ||
                BinaryPrimitives.ReadInt16LittleEndian(header.Slice(20, 2)) != 1 ||
                BinaryPrimitives.ReadInt16LittleEndian(header.Slice(22, 2)) != 1 ||
                BinaryPrimitives.ReadInt32LittleEndian(header.Slice(24, 4)) != 48000 ||
                BinaryPrimitives.ReadInt16LittleEndian(header.Slice(34, 2)) != 16)
                continue;

            int dataLength = Math.Clamp(
                BinaryPrimitives.ReadInt32LittleEndian(header.Slice(40, 4)), 0, bytes.Length - 44);
            dataLength &= ~1;
            ReadOnlySpan<short> pcm = MemoryMarshal.Cast<byte, short>(bytes.AsSpan(44, dataLength));
            if (pcm.IsEmpty) continue;

            var samples = new float[pcm.Length];
            for (int i = 0; i < pcm.Length; i++) samples[i] = pcm[i] / 32768f;
            string name = resource[4..];
            clips[name] = samples;
        }

        return clips;
    }
}
