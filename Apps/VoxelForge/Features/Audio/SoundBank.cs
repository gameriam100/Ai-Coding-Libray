namespace VoxelForge.Native;

/// <summary>Loads the bundled 48 kHz mono sound effects once during startup.</summary>
internal static class SoundBank
{
    private static readonly IReadOnlyDictionary<string, float[]> Clips =
        AudioAssetArchive.LoadDirectory("Apps/VoxelForge/Assets/SFX", channels: 1);

    public static int ClipCount => Clips.Count;

    public static float[]? Get(string name) => Clips.GetValueOrDefault(name);
}
