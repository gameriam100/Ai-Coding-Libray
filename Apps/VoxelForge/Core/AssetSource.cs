using System.IO;
using System.Reflection;

namespace VoxelForge.Native;

/// <summary>
/// The files the program cannot start without. Each one is built into the exe, so the exe
/// works alone. A copy next to the exe wins only for what players edit (<see cref="Editable"/>);
/// code such as shaders always comes from the exe, so a file left over from an older
/// version cannot undo an update.
/// </summary>
internal static class AssetSource
{
    public const string BlockAtlas = "Assets/Textures/block_texture_atlas_16x16.png";
    public const string NatureAtlas = "Assets/Textures/block_nature_atlas_16x16.png";
    public const string ColorAtlas = "Assets/Textures/block_color_atlas_16x16.png";
    public const string SkyConfig = "Sky/sky.config.json";
    public const string SkyVertexShader = "Sky/Shaders/skybox.vert";
    public const string SkyFragmentShader = "Sky/Shaders/skybox.frag";

    /// <summary>Also the embedded resource names; the project file lists the same ones.</summary>
    public static readonly string[] Files =
        [BlockAtlas, NatureAtlas, ColorAtlas, SkyConfig, SkyVertexShader, SkyFragmentShader];

    public static readonly string[] Editable = [BlockAtlas, NatureAtlas, ColorAtlas, SkyConfig];

    public static Stream Open(string name) => Open(AppContext.BaseDirectory, typeof(AssetSource).Assembly, name);

    public static Stream Open(string directory, Assembly builtIn, string name)
    {
        string path = Path.Combine(directory, name.Replace('/', Path.DirectorySeparatorChar));
        if (Editable.Contains(name) && File.Exists(path)) return File.OpenRead(path);
        return builtIn.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException("A built-in VoxelForge file is missing.", path);
    }

    public static string ReadText(string name)
    {
        using var reader = new StreamReader(Open(name));
        return reader.ReadToEnd();
    }
}
