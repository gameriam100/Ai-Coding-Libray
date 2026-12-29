using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VoxelForge.Native;

/// <summary>
/// Small owned window shown while the world is restored and its first nearby
/// chunk meshes are prepared and uploaded. It stays outside the native GL popup.
/// </summary>
internal sealed class StartupLoadingWindow : Window
{
    public StartupLoadingWindow()
    {
        Title = "VoxelForge loading";
        Width = 440;
        Height = 154;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(22, 27, 34));
        Foreground = new SolidColorBrush(Color.FromRgb(238, 242, 247));
        Content = CreateContent();
    }

    private static UIElement CreateContent()
    {
        var panel = new Grid { Margin = new Thickness(30, 24, 30, 22) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = "Loading your world",
            FontSize = 23,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250))
        };
        Grid.SetRow(title, 0);
        panel.Children.Add(title);

        var detail = new TextBlock
        {
            Text = "Preparing nearby chunks, lighting, and graphics...",
            FontSize = 13,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(176, 188, 202))
        };
        Grid.SetRow(detail, 1);
        panel.Children.Add(detail);

        var progress = new ProgressBar
        {
            Height = 5,
            IsIndeterminate = true,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Color.FromRgb(45, 54, 65)),
            Foreground = new SolidColorBrush(Color.FromRgb(70, 150, 220))
        };
        Grid.SetRow(progress, 3);
        panel.Children.Add(progress);
        return panel;
    }
}
