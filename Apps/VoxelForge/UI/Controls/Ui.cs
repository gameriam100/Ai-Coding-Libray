using System.Windows;

namespace VoxelForge.Native;

/// <summary>Attached values read by the button template.</summary>
public static class Ui
{
    /// <summary>Segoe Fluent / MDL2 glyph shown left of the label.</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));

    /// <summary>Marks the active choice of a toggle group.</summary>
    public static readonly DependencyProperty SelectedProperty = DependencyProperty.RegisterAttached(
        "Selected", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false));

    /// <summary>Icon over the word instead of left of it, for narrow buttons.</summary>
    public static readonly DependencyProperty StackedProperty = DependencyProperty.RegisterAttached(
        "Stacked", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false));

    public static bool GetStacked(DependencyObject target) => (bool)target.GetValue(StackedProperty);
    public static void SetStacked(DependencyObject target, bool value) => target.SetValue(StackedProperty, value);
    public static string GetIcon(DependencyObject target) => (string)target.GetValue(IconProperty);
    public static void SetIcon(DependencyObject target, string value) => target.SetValue(IconProperty, value);
    public static bool GetSelected(DependencyObject target) => (bool)target.GetValue(SelectedProperty);
    public static void SetSelected(DependencyObject target, bool value) => target.SetValue(SelectedProperty, value);
}
