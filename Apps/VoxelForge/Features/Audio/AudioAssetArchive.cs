using System.IO.Compression;
using NAudio.Wave;

namespace VoxelForge.Native;

/// <summary>
/// Reads the compact MP3 audio pack embedded in the executable.
/// Decoding happens once during startup, never on the audio callback.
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
                    !entry.FullName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                    continue;

                string name = Path.GetFileNameWithoutExtension(entry.FullName);
                float[]? samples = Decode(entry, channels);
                if (samples is { Length: > 0 }) result[name] = samples;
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

        // NAudio 3.4 routes MP3 streams through Windows Media Foundation and
        // exposes decoded, normalized float samples through AudioFileReader.
        using var reader = new AudioFileReader(encoded);
        if (reader.WaveFormat.SampleRate != SampleRate ||
            reader.WaveFormat.Channels != expectedChannels)
        {
            System.Diagnostics.Trace.WriteLine(
                $"Audio format mismatch for {entry.FullName}: " +
                $"{reader.WaveFormat.SampleRate} Hz, {reader.WaveFormat.Channels} channel(s).");
            return null;
        }

        int maximumSamples = SampleRate * expectedChannels * MaximumDecodedSeconds;
        int estimated = (int)Math.Clamp(
            Math.Ceiling(reader.TotalTime.TotalSeconds * SampleRate * expectedChannels) + 8192,
            8192,
            maximumSamples);
        var samples = new float[estimated];
        int written = 0;

        while (true)
        {
            if (written == samples.Length)
            {
                if (samples.Length >= maximumSamples)
                    throw new InvalidDataException($"Audio asset is too long: {entry.FullName}");
                Array.Resize(ref samples, Math.Min(maximumSamples, samples.Length * 2));
            }

            int read = reader.Read(samples, written, samples.Length - written);
            if (read <= 0) break;
            written += read;
        }

        if (written == 0) return null;
        Array.Resize(ref samples, written);
        return samples;
    }

    private static byte[]? ReadArchive()
    {
        using Stream? source = typeof(AudioAssetArchive).Assembly
            .GetManifestResourceStream("VoxelForge.AudioAssets.zip");
        if (source is null)
        {
            System.Diagnostics.Trace.WriteLine(
                "VoxelForge audio archive is not embedded. Rebuild using the bundled Assets/VoxelForge_AudioAssets.zip.");
            return null;
        }

        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }
}
