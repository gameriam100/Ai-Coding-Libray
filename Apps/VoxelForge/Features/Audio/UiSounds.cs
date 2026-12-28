using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private int _uiSoundCount;
    private long _lastUiHoverTimestamp;

    static MainWindow()
    {
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler(OnAnyClick));
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent, new RoutedEventHandler(OnAnyClick));
        EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.MouseEnterEvent, new MouseEventHandler(OnAnyHover));
    }

    private void PlayUi(string name, float gain = 0.6f)
    {
        Interlocked.Increment(ref _uiSoundCount);
        _positionalAudio?.PlayUi(name, gain);
    }

    private static void OnAnyClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current?.MainWindow is not MainWindow window) return;
        int before = Volatile.Read(ref window._uiSoundCount);
        string name = sender is ToggleButton ? "ui_toggle" : "ui_click";
        // Defer generic feedback so the action can choose a more specific effect.
        window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (Volatile.Read(ref window._uiSoundCount) == before)
                window.PlayUi(name);
        }));
    }

    private static void OnAnyHover(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement { IsEnabled: true } ||
            Application.Current?.MainWindow is not MainWindow window)
            return;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previous = Interlocked.Read(ref window._lastUiHoverTimestamp);
        if (now - previous < System.Diagnostics.Stopwatch.Frequency / 14)
            return;
        if (Interlocked.CompareExchange(ref window._lastUiHoverTimestamp, now, previous) == previous)
            window.PlayUi("ui_hover", 0.24f);
    }
}
