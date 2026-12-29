using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace VoxelForge.Native;

/// <summary>
/// Reads the WAV assets from the embedded publish archive or the adjacent
/// development archive. Decoding happens once during startup.
/// </summary>
internal static class AudioAssetArchive
{
    private const int SampleRate = 48000;
    private const int MaximumDecodedSeconds = 30;
    private static readonly byte[]? ArchiveBytes = ReadArchive();

    public static IReadOnlyDictionary<string, float[]> LoadDirectory(string directory, int channels)
    {
        var result = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        if (ArchiveBytes is null) return result;

        try
        {
            using var archiveStream = new MemoryStream(ArchiveBytes, writable: false);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
            string prefix = directory.TrimEnd('/') + "/";
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !entry.FullName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    string name = Path.GetFileNameWithoutExtension(entry.FullName);
                    float[]? samples = Decode(entry, channels);
                    if (samples is { Length: > 0 }) result[name] = samples;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"Audio effect decode failed for {entry.FullName}: {ex}");
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Audio archive read failed for {directory}: {ex}");
        }

        return result;
    }

    public static float[]? LoadFile(string path, int channels)
    {
        if (ArchiveBytes is null) return null;

        try
        {
            using var archiveStream = new MemoryStream(ArchiveBytes, writable: false);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
            ZipArchiveEntry? entry = archive.GetEntry(path);
            return entry is null ? null : Decode(entry, channels);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Audio asset read failed for {path}: {ex}");
            return null;
        }
    }

    private static float[]? Decode(ZipArchiveEntry entry, int expectedChannels)
    {
        using var encoded = new MemoryStream();
        using (Stream source = entry.Open()) source.CopyTo(encoded);
        encoded.Position = 0;

        using var reader = new WaveFileReader(encoded);
        WaveFormat format = reader.WaveFormat;
        if (format.Encoding != WaveFormatEncoding.Pcm ||
            format.SampleRate != SampleRate ||
            format.Channels != expectedChannels ||
            format.BitsPerSample != 16)
        {
            System.Diagnostics.Trace.WriteLine(
                $"Audio format mismatch for {entry.FullName}: {format.Encoding}, " +
                $"{format.SampleRate} Hz, {format.Channels} channel(s), {format.BitsPerSample}-bit.");
            return null;
        }

        if (reader.Length <= 0 || reader.Length > SampleRate * expectedChannels * 2L * MaximumDecodedSeconds)
            throw new InvalidDataException($"Audio asset has an invalid size: {entry.FullName}");

        byte[] bytes = new byte[(int)reader.Length];
        reader.ReadExactly(bytes);
        ReadOnlySpan<short> pcm = MemoryMarshal.Cast<byte, short>(bytes.AsSpan(0, bytes.Length & ~1));
        var samples = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) samples[i] = pcm[i] / 32768f;
        return samples;
    }

    private static byte[]? ReadArchive()
    {
        using Stream? embedded = typeof(AudioAssetArchive).Assembly
            .GetManifestResourceStream("VoxelForge.AudioAssets.zip");
        if (embedded is not null)
        {
            using var buffer = new MemoryStream();
            embedded.CopyTo(buffer);
            return buffer.ToArray();
        }

        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "VoxelForge_AudioAssets.zip");
        if (File.Exists(path)) return File.ReadAllBytes(path);

        System.Diagnostics.Trace.WriteLine(
            "VoxelForge audio archive is missing. Add Assets/VoxelForge_AudioAssets.zip before building.");
        return null;
    }
}
