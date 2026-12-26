using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private BitmapSource CreateColorWheelBitmap()
    {
        const int size = 184;
        const double center = (size - 1) / 2.0;
        double radius = center - 1;
        byte[] pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - center, dy = y - center;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            int p = (y * size + x) * 4;
            if (distance > radius) { pixels[p + 3] = 0; continue; }
            double hue = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 360.0) % 360.0;
            Color c = HsvToColor(hue, Math.Clamp(distance / radius, 0, 1));
            pixels[p] = c.B; pixels[p + 1] = c.G; pixels[p + 2] = c.R; pixels[p + 3] = 255;
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Color HsvToColor(double hue, double saturation)
    {
        double chroma = saturation, h = hue / 60.0, x = chroma * (1 - Math.Abs(h % 2 - 1));
        (double r, double g, double b) = h switch
        {
            < 1 => (chroma, x, 0d), < 2 => (x, chroma, 0d), < 3 => (0d, chroma, x),
            < 4 => (0d, x, chroma), < 5 => (x, 0d, chroma), _ => (chroma, 0d, x)
        };
        double m = 1 - chroma;
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    private void ColorWheelImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pendingColorBlock is null) return;
        Point point = e.GetPosition(ColorWheelImage);
        double dx = point.X * 184 / Math.Max(1, ColorWheelImage.ActualWidth) - 91.5;
        double dy = point.Y * 184 / Math.Max(1, ColorWheelImage.ActualHeight) - 91.5;
        double distance = Math.Min(90, Math.Sqrt(dx * dx + dy * dy));
        double hue = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 360.0) % 360.0;
        _pendingBlockColor = HsvToColor(hue, distance / 90.0);
        UpdateColorSelectionPreview();
        e.Handled = true;
    }

    private void UpdateColorSelectionPreview()
    {
        ColorSelectionPreview.Background = new SolidColorBrush(_pendingBlockColor);
        ColorSelectionHex.Text = $"#{_pendingBlockColor.R:X2}{_pendingBlockColor.G:X2}{_pendingBlockColor.B:X2}";
    }

    private static BitmapSource TintColorBlockTexture(BitmapSource source, Color tint)
    {
        BitmapSource converted = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[16 * 16 * 4];
        converted.CopyPixels(pixels, 16 * 4, 0);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            // Modulate the existing texture channels directly; preserve its pixel detail and hue.
            pixels[i] = (byte)((pixels[i] * tint.B + 127) / 255);
            pixels[i + 1] = (byte)((pixels[i + 1] * tint.G + 127) / 255);
            pixels[i + 2] = (byte)((pixels[i + 2] * tint.R + 127) / 255);
        }
        var result = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
        result.Freeze();
        return result;
    }

    private void ApplyColorBlockTint(BlockDefinition block, Color tint)
    {
        if (block.Category != "color" || block.OriginalTopTexture is null ||
            block.OriginalSideTexture is null || block.OriginalBottomTexture is null) return;
        block.Color = tint;
        block.TopTexture = TintColorBlockTexture(block.OriginalTopTexture, tint);
        block.SideTexture = TintColorBlockTexture(block.OriginalSideTexture, tint);
        block.BottomTexture = TintColorBlockTexture(block.OriginalBottomTexture, tint);
        block.Texture = block.SideTexture;
    }

    private BlockDefinition CreateCustomColorBlock(BlockDefinition source, Color tint)
    {
        BlockDefinition template = _blocks.FirstOrDefault(block =>
            block.Id == source.ColorSourceId && block.Category == "color") ?? source;
        string hex = $"{tint.R:X2}{tint.G:X2}{tint.B:X2}";
        string id = BlockIds.Color(template.Id, tint.R, tint.G, tint.B);
        BlockDefinition? existing = _blocks.FirstOrDefault(block =>
            string.Equals(block.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.IsDeleted = false;
            ApplyColorBlockTint(existing, tint);
            return existing;
        }

        var custom = new BlockDefinition(id, $"{template.Name} #{hex}", "color", tint)
        {
            ColorSourceId = template.Id,
            IsCustom = true,
            OriginalTopTexture = template.OriginalTopTexture,
            OriginalSideTexture = template.OriginalSideTexture,
            OriginalBottomTexture = template.OriginalBottomTexture
        };
        ApplyColorBlockTint(custom, tint);
        _blocks.Add(custom);
        _voxels.RegisterBlock(custom);
        _blockLayerBases[custom.Id] = (_blocks.Count - 1) * 3;
        return custom;
    }

    private const string SolidColorSource = BlockIds.SolidColorSource;

    private BlockDefinition CreateSolidColorBlock(Color tint)
    {
        string hex = $"{tint.R:X2}{tint.G:X2}{tint.B:X2}";
        string id = BlockIds.Color(SolidColorSource, tint.R, tint.G, tint.B);
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id);
        if (block is null)
        {
            var white = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null,
                Enumerable.Repeat((byte)255, 16 * 16 * 4).ToArray(), 16 * 4);
            white.Freeze();
            block = new BlockDefinition(id, $"Color #{hex}", "color", tint)
            {
                ColorSourceId = SolidColorSource,
                IsCustom = true,
                OriginalTopTexture = white,
                OriginalSideTexture = white,
                OriginalBottomTexture = white
            };
            _blocks.Add(block);
            _voxels.RegisterBlock(block);
            _blockLayerBases[block.Id] = (_blocks.Count - 1) * 3;
        }
        block.IsDeleted = false;
        ApplyColorBlockTint(block, tint);
        return block;
    }

    private void SetMakerColorScreen(bool active)
    {
        Visibility others = active ? Visibility.Collapsed : Visibility.Visible;
        BlockPaletteSearchBox.Visibility = others;
        BlockPaletteGrid.Visibility = others;
        BlockHomeScreen.Visibility = others;
        BlockPaletteScreen.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active) BlockPaletteTitle.Text = "Solid Color Block";
    }

    private void SubmitBlockColor_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingColorBlock is null) return;
        if (_isBuildingCustomBlock || _pendingColorBlock.ColorSourceId == SolidColorSource)
        {
            BlockDefinition solid = CreateSolidColorBlock(_pendingBlockColor);
            _glAtlasRevision++;
            SelectBlock(solid.Id);
        }
        else
        {
            // Only this palette tile changes colour; placed cells keep theirs.
            SetTileColor(_pendingColorBlock, _pendingBlockColor);
        }
        RequestViewportRender();
        ShowStatus($"\u25A0 #{_pendingBlockColor.R:X2}{_pendingBlockColor.G:X2}{_pendingBlockColor.B:X2}");
    }

    private void BlockPaletteSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BlockPaletteGrid is not null) PopulateBlockPalette();
    }

    private void RefreshCustomBlock(BlockDefinition block, string status)
    {
        RefreshOrientedVariants();
        _paletteBlocksCache.Remove("custom");
        _paletteElementCache.Remove("custom");
        _glAtlasRevision++;
        _activeCategory = "custom";
        BlockPaletteSearchBox.Clear();
        BlockHomeScreen.Visibility = Visibility.Collapsed;
        BlockPaletteScreen.Visibility = Visibility.Visible;
        BlockPaletteTitle.Text = "Custom Blocks";
        PopulateBlockPalette(forceRebuild: true);
        SelectBlock(block.Id);
        RequestViewportRender();
        ScheduleAutosave();
        ShowStatus(status);
    }

    private void RenameCustomBlock(string id)
    {
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (block is null) return;
        string? name = PromptForBlockName("Rename custom block", block.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        block.Name = name.Trim()[..Math.Min(32, name.Trim().Length)];
        RefreshCustomBlock(block, $"Renamed custom block to '{block.Name}'.");
    }

    private void EditCustomTextureBlock(string id)
    {
        BlockDefinition? block = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (block is null || block.TopTexture is null || block.SideTexture is null || block.BottomTexture is null) return;
        var editor = new TextureMakerWindow(block.Name, block.TopTexture, block.SideTexture, block.BottomTexture) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is not TextureMakerResult result) return;
        block.Name = result.Name.Length > 32 ? result.Name[..32] : result.Name;
        block.TopTexture = block.OriginalTopTexture = result.Top;
        block.SideTexture = block.OriginalSideTexture = result.Middle;
        block.BottomTexture = block.OriginalBottomTexture = result.Bottom;
        block.Texture = result.Middle;
        RefreshCustomBlock(block, $"Updated custom block '{block.Name}'.");
    }

    private void DuplicateCustomTextureBlock(string id)
    {
        BlockDefinition? source = _blocks.FirstOrDefault(item => item.Id == id && item.IsCustom && !item.IsDeleted);
        if (source is null || source.TopTexture is null || source.SideTexture is null || source.BottomTexture is null) return;
        string name = source.Name + " Copy";
        if (name.Length > 32) name = name[..32];
        BlockDefinition duplicate = AddCustomTextureBlock(
            "custom_texture_" + Guid.NewGuid().ToString("N"),
            name, source.TopTexture, source.SideTexture, source.BottomTexture);
        duplicate.CustomShapeVoxels = source.CustomShapeVoxels is null ? null : (bool[])source.CustomShapeVoxels.Clone();
        duplicate.CustomShapeMaterials = (byte[]?)source.CustomShapeMaterials?.Clone();
        duplicate.CustomShapeColorIds = source.CustomShapeColorIds;
        RefreshCustomBlock(duplicate, $"Duplicated '{source.Name}' as '{duplicate.Name}'.");
    }

    private string? PromptForBlockName(string title, string initialValue)
    {
        var dialog = new Window
        {
            Title = title,
            Owner = this,
            Width = 360,
            Height = 155,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White
        };
        var layout = new StackPanel { Margin = new Thickness(14) };
        var input = new TextBox { Text = initialValue, Padding = new Thickness(7), MaxLength = 32 };
        layout.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 7, 0), IsCancel = true };
        var accept = new Button { Content = "Rename", Padding = new Thickness(12, 5, 12, 5), IsDefault = true };
        accept.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        input.Focus();
        input.SelectAll();
        return dialog.ShowDialog() == true ? input.Text : null;
    }

    private void BlockPalette_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (BlockPaletteScreen.Visibility != Visibility.Visible) return;
        var blocks = GetActivePaletteBlocks();
        if (blocks.Count == 0) return;
        if (e.Delta == 0) return;
        int increment = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 5 : 1;
        _activePaletteIndex = Math.Clamp(_activePaletteIndex + (e.Delta < 0 ? increment : -increment), 0, blocks.Count - 1);
        SelectBlock(blocks[_activePaletteIndex].Id);
        e.Handled = true;
    }

    private static string ShortBlockName(string value) => value.Replace(" Concrete", "").Replace(" Wool", "");

}
