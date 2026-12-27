namespace VoxelForge.Native;

/// <summary>One name on the Credits page: what they did, and the versions they added.</summary>
internal sealed record Credit(string Name, string Role, params string[] Versions)
{
    public string Line => string.Join(" \u00B7 ", Role.Length > 0 ? Versions.Prepend(Role) : Versions);
}

/// <summary>The Credits page is built from these lists.</summary>
internal static class Credits
{
    /// <summary>
    /// GitHub names. Whoever adds a version adds their name and that version here
    /// (AGENTS.md); a test fails when the project's version is missing.
    /// </summary>
    public static readonly Credit[] Contributors =
    [
        new("gameriam100", "Creator"),
        new("PolymorphicAgent", "", "1.7.0", "1.7.1")
    ];

    public static readonly Credit[] Thanks =
    [
        new("ChatGPT \u2014 OpenAI", "AI coding"),
        new("Claude \u2014 Anthropic", "AI coding"),
        new("Microsoft", ".NET, WPF"),
        new("OpenTK contributors", "OpenTK"),
        new("NAudio contributors", "NAudio"),
        new("Khronos Group", "OpenGL")
    ];
}
