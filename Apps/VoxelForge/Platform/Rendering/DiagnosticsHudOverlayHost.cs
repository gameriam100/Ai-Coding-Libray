using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace VoxelForge.Native;

internal sealed class DiagnosticsHudOverlayHost : IDisposable
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpShowWindow = 0x0040;

    private HwndSource? _source;
    private int _lastWidth;
    private int _lastHeight;

    /// <summary>The test box is off unless asked for in Settings.</summary>
    public bool Shown
    {
        get => _shown;
        set
        {
            if (_shown == value) return;
            _shown = value;
            _lastWidth = _lastHeight = 0;
            if (_source is not null) ShowWindow(_source.Handle, value ? 4 /* no activate */ : 0);
        }
    }
    private bool _shown;

    public Border Border { get; }
    public TextBlock DiagnosticsText { get; }
    public TextBlock FirstPersonInputText { get; }
    public Button RunButton { get; }
    public Button StopButton { get; }
    public TextBlock StatusText { get; }
    public TextBlock ResultsText { get; }

    public DiagnosticsHudOverlayHost(
        RoutedEventHandler runBenchmark,
        RoutedEventHandler stopBenchmark,
        RoutedEventHandler copyDiagnostics)
    {
        DiagnosticsText = new TextBlock
        {
            Text = "FPS — · — ms · CPU — · GPU — · RAM —",
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 400
        };

        FirstPersonInputText = new TextBlock
        {
            Text = "First-person input: idle",
            Foreground = new SolidColorBrush(Color.FromRgb(191, 219, 254)),
            FontSize = 9,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 410,
            Margin = new Thickness(0, 4, 0, 0)
        };

        RunButton = CreateButton("Run Full Tests", Color.FromRgb(37, 99, 235), Color.FromRgb(59, 130, 246));
        StopButton = CreateButton("Stop", Color.FromRgb(127, 29, 29), Color.FromRgb(153, 27, 27));
        StopButton.Visibility = Visibility.Collapsed;
        Button copyButton = CreateButton("Copy diagnostics", Color.FromRgb(51, 65, 85), Color.FromRgb(100, 116, 139));
        RunButton.Click += runBenchmark;
        StopButton.Click += stopBenchmark;
        copyButton.Click += copyDiagnostics;

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0)
        };
        buttonRow.Children.Add(RunButton);
        buttonRow.Children.Add(StopButton);
        buttonRow.Children.Add(copyButton);

        StatusText = new TextBlock
        {
            Text = "Ready",
            Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            FontSize = 10,
            Margin = new Thickness(0, 5, 0, 0)
        };
        ResultsText = new TextBlock
        {
            Text = string.Empty,
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            FontSize = 9,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var resultsScroll = new ScrollViewer
        {
            MaxHeight = 280,
            Margin = new Thickness(0, 5, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = ResultsText
        };
        var content = new StackPanel();
        content.Children.Add(DiagnosticsText);
        content.Children.Add(FirstPersonInputText);
        content.Children.Add(buttonRow);
        content.Children.Add(StatusText);
        content.Children.Add(resultsScroll);

        Border = new Border
        {
            Width = 430,
            Padding = new Thickness(9, 7, 9, 7),
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.FromRgb(27, 38, 53)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(102, 120, 138)),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            Child = content
        };
    }

    public void Attach(IntPtr parentHandle)
    {
        if (_source is not null || parentHandle == IntPtr.Zero) return;
        var parameters = new HwndSourceParameters("VoxelForge Diagnostics HUD", 430, 120)
        {
            ParentWindow = parentHandle,
            WindowStyle = WsChild | (_shown ? WsVisible : 0) | WsClipSiblings | WsClipChildren,
            ExtendedWindowStyle = WsExNoActivate | WsExToolWindow
        };
        _source = new HwndSource(parameters);
        _source.RootVisual = Border;
    }

    public void UpdateBounds(int parentWidth, int parentHeight)
    {
        if (_source is null || !_shown || parentWidth < 180 || parentHeight < 90) return;
        int width = Math.Min(430, parentWidth - 16);
        int maximumHeight = Math.Max(76, Math.Min(460, parentHeight - 16));
        Border.Width = width;
        Border.Measure(new Size(width, maximumHeight));
        int height = Math.Clamp((int)Math.Ceiling(Border.DesiredSize.Height), 76, maximumHeight);
        if (_lastWidth == width && _lastHeight == height) return;
        _lastWidth = width;
        _lastHeight = height;
        SetWindowPos(_source.Handle, IntPtr.Zero, Math.Max(8, parentWidth - width - 8), 8,
            width, height, SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow);
    }

    public void Dispose()
    {
        if (_source is null) return;
        _source.RootVisual = null;
        _source.Dispose();
        _source = null;
    }

    private static Button CreateButton(string label, Color background, Color border)
    {
        return new Button
        {
            Content = label,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 5, 0),
            Background = new SolidColorBrush(background),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(border),
            FontSize = 10,
            Focusable = false,
            IsTabStop = false
        };
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);
}
