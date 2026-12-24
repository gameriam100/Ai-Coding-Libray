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
    private void SetSelectionCorner(Cell cell)
    {
        if (_selectionA is null || _selectionB is not null)
        {
            _selectionA = cell;
            _selectionB = null;
            _selectionPickMode = 0;
            ShowStatus($"Position 1 set: {cell.X}, {cell.Y}, {cell.Z}. Right-click Position 2.");
        }
        else
        {
            _selectionB = cell;
            _selectionPickMode = 0;
            if (_editorMode == "Selection")
                ShowStatus($"Position 2 set: {cell.X}, {cell.Y}, {cell.Z}. Press Enter to apply the selected area operation.");
            else
                ShowStatus($"Selection created at Position 2: {cell.X}, {cell.Y}, {cell.Z}. Press E to save the structure.");
        }
        UpdateSelectionInfo();
        UpdateSelectionVisual();
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void CancelSelectionPick_Click(object sender, RoutedEventArgs e) => CancelSelectionPick();

    private void CancelSelectionPick()
    {
        _selectionPickMode = 0;
        UpdateSelectionInfo();
        UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
        ShowStatus("Selection corner picking cancelled.");
    }

    private void UpdateSelectionPickBanner()
    {
        if (SelectionPickBanner is not null) SelectionPickBanner.Visibility = Visibility.Collapsed;
    }

    private void ApplySelectionModeLayout()
    {
        if (SectionSelection is not null)
            SectionSelection.Visibility = _selectionModeEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectionActionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !_editorStateInitialized) return;
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void UpdateSelectionActionDescription() { }

    private void UpdateSelectionOperationPreview(Cell? hoveredCell)
    {
        if (!_selectionVisible)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }
        Cell? start = _selectionA;
        Cell? end = _selectionB;
        if (start is Cell first && end is null)
            end = hoveredCell ?? first;
        else if (start is null && hoveredCell is Cell hovered)
            start = end = hovered;

        if (!start.HasValue || !end.HasValue)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            CoordinatesLabel.Text = hoveredCell is Cell coordinate
                ? $"X {coordinate.X}  Y {coordinate.Y}  Z {coordinate.Z}"
                : "—";
            return;
        }

        Cell firstCorner = start.Value;
        Cell secondCorner = end.Value;
        string action = (SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill";
        string signature = $"selection-outer:{firstCorner.X},{firstCorner.Y},{firstCorner.Z}:{secondCorner.X},{secondCorner.Y},{secondCorner.Z}|{action}|{_selectionPickMode}";
        if (signature == _lastPreviewSignature) return;
        _lastPreviewSignature = signature;
        SetPreviewGeometry(BuildSelectionOutlinePreviewVertices(firstCorner, secondCorner));

        long sizeX = Math.Abs((long)firstCorner.X - secondCorner.X) + 1;
        long sizeY = Math.Abs((long)firstCorner.Y - secondCorner.Y) + 1;
        long sizeZ = Math.Abs((long)firstCorner.Z - secondCorner.Z) + 1;
        long volume = sizeX * sizeY * sizeZ;
        CoordinatesLabel.Text = $"{action.ToUpperInvariant()} · {sizeX}×{sizeY}×{sizeZ} · {volume:N0} BLOCKS";
        ModeLabelText(true);
    }

    private void SelectionView_Click(object sender, RoutedEventArgs e)
    {
        if (!_editorStateInitialized) return;
        if (_isInteractive && _interactiveMenuOpen) CloseInteractiveMenu();
        else if (!_isInteractive) EnterInteractiveMode();
    }

    private void SelectionVisible_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _selectionVisible = SelectionVisibleBox.IsChecked == true;
        UpdateSelectionVisual();
    }

    private void ResetSelection_Click(object sender, RoutedEventArgs e)
    {
        _selectionA = null; _selectionB = null; _selectionPickMode = 0;
        UpdateSelectionInfo(); UpdateSelectionVisual(); UpdateSelectionPickBanner();
        _lastPreviewSignature = null;
        UpdatePreview(_lastPreviewPoint, minimumIntervalMilliseconds: 0);
    }

    private void UpdateSelectionInfo()
    {
        if (SelectionInfoLabel is null) return;
        if (_selectionPickMode == 1)
        {
            SelectionInfoLabel.Text = "Pick Position 1 · Right-click a block";
            return;
        }
        if (_selectionPickMode == 2)
        {
            SelectionInfoLabel.Text = "Pick Position 2 · Right-click a block";
            return;
        }
        if (_selectionA is not Cell a || _selectionB is not Cell b)
        {
            SelectionInfoLabel.Text = _selectionA is null
                ? "Right-click Position 1 to start"
                : "Right-click Position 2 to finish";
            return;
        }
        int sx = Math.Abs(a.X - b.X) + 1, sy = Math.Abs(a.Y - b.Y) + 1, sz = Math.Abs(a.Z - b.Z) + 1;
        SelectionInfoLabel.Text = $"Pos 2 · {sx} × {sy} × {sz}";
    }

}
