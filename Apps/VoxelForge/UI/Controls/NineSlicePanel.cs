using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VoxelForge.Native;

public sealed class NineSlicePanel : Decorator
{
    public static readonly DependencyProperty ImageSourceProperty =
        DependencyProperty.Register(nameof(ImageSource), typeof(ImageSource), typeof(NineSlicePanel),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnImageChanged));

    public static readonly DependencyProperty BackgroundProperty =
        DependencyProperty.Register(nameof(Background), typeof(Brush), typeof(NineSlicePanel),
            new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BackgroundInsetProperty =
        DependencyProperty.Register(nameof(BackgroundInset), typeof(double), typeof(NineSlicePanel),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PaddingProperty =
        DependencyProperty.Register(nameof(Padding), typeof(Thickness), typeof(NineSlicePanel),
            new FrameworkPropertyMetadata(new Thickness(12), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty SliceSizeProperty =
        DependencyProperty.Register(nameof(SliceSize), typeof(double), typeof(NineSlicePanel),
            new FrameworkPropertyMetadata(12d, FrameworkPropertyMetadataOptions.AffectsRender));

    private BitmapSource[]? _slices;

    public NineSlicePanel() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);

    public double BackgroundInset
    {
        get => (double)GetValue(BackgroundInsetProperty);
        set => SetValue(BackgroundInsetProperty, value);
    }

    public ImageSource? ImageSource
    {
        get => (ImageSource?)GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    public Brush Background
    {
        get => (Brush)GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public Thickness Padding
    {
        get => (Thickness)GetValue(PaddingProperty);
        set => SetValue(PaddingProperty, value);
    }

    public double SliceSize
    {
        get => (double)GetValue(SliceSizeProperty);
        set => SetValue(SliceSizeProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var inset = Padding;
        var childConstraint = new Size(
            Math.Max(0, constraint.Width - inset.Left - inset.Right),
            Math.Max(0, constraint.Height - inset.Top - inset.Bottom));
        Child?.Measure(childConstraint);
        var desired = Child?.DesiredSize ?? new Size();
        return new Size(desired.Width + inset.Left + inset.Right, desired.Height + inset.Top + inset.Bottom);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var p = Padding;
        Child?.Arrange(new Rect(p.Left, p.Top,
            Math.Max(0, arrangeSize.Width - p.Left - p.Right),
            Math.Max(0, arrangeSize.Height - p.Top - p.Bottom)));
        return arrangeSize;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawRectangle(Background, null, new Rect(BackgroundInset, BackgroundInset,
            Math.Max(0, RenderSize.Width - BackgroundInset * 2),
            Math.Max(0, RenderSize.Height - BackgroundInset * 2)));
        EnsureSlices();
        if (_slices is not { Length: 9 } slices) return;

        double sourceSlice = Math.Max(1, SliceSize);
        double left = Math.Min(sourceSlice, RenderSize.Width / 2);
        double top = Math.Min(sourceSlice, RenderSize.Height / 2);
        double right = left;
        double bottom = top;
        double centerWidth = Math.Max(0, RenderSize.Width - left - right);
        double centerHeight = Math.Max(0, RenderSize.Height - top - bottom);

        Rect[] destinations =
        [
            new(0, 0, left, top), new(left, 0, centerWidth, top), new(left + centerWidth, 0, right, top),
            new(0, top, left, centerHeight), new(left, top, centerWidth, centerHeight), new(left + centerWidth, top, right, centerHeight),
            new(0, top + centerHeight, left, bottom), new(left, top + centerHeight, centerWidth, bottom), new(left + centerWidth, top + centerHeight, right, bottom)
        ];

        for (int i = 0; i < slices.Length; i++)
        {
            if (destinations[i].Width > 0 && destinations[i].Height > 0)
                drawingContext.DrawImage(slices[i], destinations[i]);
        }
    }

    private void EnsureSlices()
    {
        if (_slices is not null || ImageSource is not BitmapSource bitmap) return;
        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        int slice = Math.Clamp((int)Math.Round(SliceSize), 1, Math.Max(1, Math.Min(width, height) / 2));
        int middleWidth = Math.Max(1, width - slice * 2);
        int middleHeight = Math.Max(1, height - slice * 2);
        Int32Rect[] regions =
        [
            new(0, 0, slice, slice), new(slice, 0, middleWidth, slice), new(width - slice, 0, slice, slice),
            new(0, slice, slice, middleHeight), new(slice, slice, middleWidth, middleHeight), new(width - slice, slice, slice, middleHeight),
            new(0, height - slice, slice, slice), new(slice, height - slice, middleWidth, slice), new(width - slice, height - slice, slice, slice)
        ];
        _slices = regions.Select(region =>
        {
            var crop = new CroppedBitmap(bitmap, region);
            if (crop.CanFreeze) crop.Freeze();
            return (BitmapSource)crop;
        }).ToArray();
    }

    private static void OnImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var panel = (NineSlicePanel)d;
        panel._slices = null;
        panel.InvalidateVisual();
    }
}
