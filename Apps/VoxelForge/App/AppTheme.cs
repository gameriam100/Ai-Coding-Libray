using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace VoxelForge.Native;

/// <summary>Puts one colour set of ThemePalette into the application, live.</summary>
internal static class AppTheme
{
    private static ResourceDictionary? _brushes;

    public static string Current { get; private set; } = ThemePalette.Dark;

    public static void Apply(string? theme)
    {
        theme = ThemePalette.Normalize(theme);
        if (_brushes is not null && theme == Current) return;
        var brushes = new ResourceDictionary();
        foreach ((string key, uint argb) in ThemePalette.Colors(theme))
        {
            var brush = new SolidColorBrush(Color.FromArgb(
                (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            brush.Freeze();
            brushes[key] = brush;
        }

        Current = theme;
        var merged = Application.Current.Resources.MergedDictionaries;
        int index = _brushes is null ? -1 : merged.IndexOf(_brushes);
        if (index < 0) merged.Add(brushes);
        else merged[index] = brushes;
        _brushes = brushes;
        foreach (Window window in Application.Current.Windows) ColorTitleBar(window);
    }

    /// <summary>Call before the window shows: its title bar then has the theme from the first frame.</summary>
    public static void Follow(Window window) => window.SourceInitialized += (_, _) => ColorTitleBar(window);

    private static void ColorTitleBar(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        int dark = Current == ThemePalette.Dark ? 1 : 0;
        // 20 is DWMWA_USE_IMMERSIVE_DARK_MODE; older Windows ignores it.
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        // Windows 10 repaints the bar only when the frame changes.
        SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
