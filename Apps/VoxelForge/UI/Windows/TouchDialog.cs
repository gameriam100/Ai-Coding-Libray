using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VoxelForge.Native;

/// <summary>Finger-sized replacements for MessageBox and the small input windows.</summary>
internal static class TouchDialog
{
    public static bool Confirm(Window owner, double scale, string title, string yes = "Delete")
    {
        var (dialog, panel) = Create(owner, scale, title);
        Buttons(dialog, panel, yes, "\uE74D", "Destructive", () => true);
        return dialog.ShowDialog() == true;
    }

    public static string? Prompt(Window owner, double scale, string title, string initial)
    {
        var (dialog, panel) = Create(owner, scale, title);
        var box = new TextBox { Text = initial, MaxLength = 64 };
        panel.Children.Add(box);
        Buttons(dialog, panel, "OK", "\uE73E", "Primary", () => !string.IsNullOrWhiteSpace(box.Text));
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog() == true ? box.Text.Trim() : null;
    }

    private static (Window, StackPanel) Create(Window owner, double scale, string title)
    {
        var panel = new StackPanel { Width = 380, Margin = new Thickness(14), LayoutTransform = new ScaleTransform(scale, scale) };
        var heading = new TextBlock
        {
            Text = title,
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(3, 0, 3, 10)
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        panel.Children.Add(heading);
        var dialog = new Window
        {
            Title = "VoxelForge",
            Owner = owner,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            ShowInTaskbar = false,
            Topmost = true, // the GL window is a popup over the owner
            Content = panel
        };
        dialog.SetResourceReference(Control.BackgroundProperty, "Panel");
        AppTheme.Follow(dialog);
        return (dialog, panel);
    }

    private static void Buttons(Window dialog, StackPanel panel, string yes, string icon, string style, Func<bool> accept)
    {
        var row = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        Ui.SetIcon(cancel, "\uE711");
        var ok = new Button { Content = yes, IsDefault = style == "Primary", Style = (Style)Application.Current.FindResource(style) };
        Ui.SetIcon(ok, icon);
        ok.Click += (_, _) => { if (accept()) dialog.DialogResult = true; };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        panel.Children.Add(row);
    }
}
