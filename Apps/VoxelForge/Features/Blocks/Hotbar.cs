using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private const int HotbarSize = 9;
    private const double HotbarSlot = 60;
    private static readonly string[] HotbarDigits =
    {
        "010110010010111", "111001111100111", "111001111001111", "101101111001001", "111100111001111",
        "111100111101111", "111001001001001", "111101111101111", "111101111001111"
    };
    private string?[]? _hotbar;
    private int _hotbarIndex;
    private Popup? _hotbarPopup;

    private string HotbarPath => System.IO.Path.Combine(AppDataFolder, "hotbar.json");

    private string?[] HotbarSlots => _hotbar ??= LoadHotbar();

    private string?[] LoadHotbar()
    {
        var slots = new string?[HotbarSize];
        try
        {
            if (File.Exists(HotbarPath))
            {
                var saved = JsonSerializer.Deserialize<string?[]>(File.ReadAllText(HotbarPath));
                if (saved is not null) Array.Copy(saved, slots, Math.Min(saved.Length, HotbarSize));
                return slots;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }

        for (int i = 0; i < Math.Min(HotbarSize, _blocks.Count); i++) slots[i] = _blocks[i].Id;
        return slots;
    }

    private void SelectHotbarSlot(int index)
    {
        SetPickArmed(false);
        PlayUi("ui_hotbar_scroll", 0.45f);
        _hotbarIndex = index;
        if (HotbarSlots[index] is string id) SelectBlock(id);
        RefreshHotbar();
    }

    private void AssignHotbarSlot(string id)
    {
        if (_exitPersistenceDisabled) return;
        if (HotbarSlots[_hotbarIndex] == id) return;
        HotbarSlots[_hotbarIndex] = id;
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(HotbarPath, JsonSerializer.Serialize(HotbarSlots));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        RefreshHotbar();
    }

    private void RefreshHotbar()
    {
        bool visible = _isInteractive && !_interactiveMenuOpen && IsActive;
        if (!visible)
        {
            if (_hotbarPopup is not null) _hotbarPopup.IsOpen = false;
            return;
        }

        _hotbarPopup ??= new Popup
        {
            PlacementTarget = OpenGlViewport,
            Placement = PlacementMode.Relative,
            AllowsTransparency = true
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < HotbarSize; i++) row.Children.Add(BuildHotbarSlot(i));
        _hotbarPopup.Child = row;
        _hotbarPopup.HorizontalOffset = (OpenGlViewport.ActualWidth - HotbarSize * HotbarSlot) / 2;
        _hotbarPopup.VerticalOffset = OpenGlViewport.ActualHeight - HotbarSlot - 16;
        _hotbarPopup.IsOpen = true;
    }

    private Border BuildHotbarSlot(int index)
    {
        var block = _blocks.FirstOrDefault(b => b.Id == HotbarSlots[index]);
        var digit = new Canvas { Width = 9, Height = 15 };
        // A chip of the slot's colour: the digit stays readable over any block picture.
        var chip = new Border
        {
            Child = digit, Padding = new Thickness(2), Margin = new Thickness(1), CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        chip.SetResourceReference(Border.BackgroundProperty, "HudBack");
        for (int p = 0; p < 15; p++)
        {
            if (HotbarDigits[index][p] != '1') continue;
            var pixel = new Rectangle { Width = 3, Height = 3 };
            pixel.SetResourceReference(Shape.FillProperty, "OverlayText");
            Canvas.SetLeft(pixel, p % 3 * 3);
            Canvas.SetTop(pixel, p / 3 * 3);
            digit.Children.Add(pixel);
        }

        var content = new Grid();
        if (block?.Texture is not null)
            content.Children.Add(ShowPixels(new Border { Margin = new Thickness(5) }, DisplayTexture(block)));
        content.Children.Add(chip);

        var slot = new Border
        {
            Width = HotbarSlot, Height = HotbarSlot,
            BorderThickness = new Thickness(index == _hotbarIndex ? 4 : 2),
            Child = content
        };
        slot.SetResourceReference(Border.BackgroundProperty, "HudBack");
        slot.SetResourceReference(Border.BorderBrushProperty, index == _hotbarIndex ? "HudSelected" : "HudEdge");
        slot.MouseLeftButtonDown += (_, _) => SelectHotbarSlot(index);
        return slot;
    }
}
