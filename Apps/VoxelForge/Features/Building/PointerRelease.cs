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
    private void WorldView_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isInteractive && !_interactiveMenuOpen && _rawMouseInput.IsRegistered)
        {
            e.Handled = true;
            return;
        }
        WorldView_MouseUpCore(e.ChangedButton, e.GetPosition(OpenGlViewport), nativeInput: false);
        RestoreInteractivePointerLockAfterButtonInput();
        e.Handled = true;
    }

    private void WorldView_MouseUpCore(MouseButton changedButton, Point viewportPoint, bool nativeInput)
    {
        if (!_editorStateInitialized) return;
        if (!TryAcceptPointerButtonTransition(changedButton, pressed: false)) return;
        if ((changedButton == MouseButton.Left && !_leftDragging && _rightDragging) ||
            (changedButton == MouseButton.Right && !_rightDragging && _leftDragging))
            return;

        if (changedButton == MouseButton.Right && _rightDragging && !UsesHoldRepeat)
        {
            Point finalPoint = _isInteractive && !_interactiveMenuOpen
                ? RendererViewportCenter
                : ToRendererViewportPoint(viewportPoint);
            HandlePlaceMovement(finalPoint);
        }
        if (changedButton == MouseButton.Left && _selectionDrag is not null)
        {
            EndSelectionHandleDrag();
            if (!nativeInput && (!_isInteractive || _interactiveMenuOpen) && Mouse.Captured == OpenGlViewport)
                Mouse.Capture(null);
            return;
        }
        if (changedButton == MouseButton.Middle)
        {
            _isOrbiting = false;
            FlushOrbitCameraUpdate();
        }
        if (changedButton == MouseButton.Left)
        {
            _leftDragging = false;
            _lastSmallBreakCell = null;
            CommitActiveVoxelStroke();
        }
        if (changedButton == MouseButton.Right)
        {
            _rightDragging = false;
            _lastSmallPlaceCell = null;
            if (_smallBlocksMode || _smallPlaceStrokeCells.Count > 0) CommitSmallPlaceStroke();
            else CommitActiveVoxelStroke();
        }
        if (!nativeInput && (!_isInteractive || _interactiveMenuOpen) &&
            !_isOrbiting && !_rightDragging && !_leftDragging &&
            Mouse.Captured == OpenGlViewport)
            Mouse.Capture(null);
        if (!_rightDragging && !_leftDragging)
        {
            if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
            {
                _strokeUndoCaptured = false;
                _drawingAxis = null;
                _editTimer.Stop();
            }
            else
            {
                _lastEditTick = DateTime.UtcNow;
                _editTimer.Start();
            }
            ScheduleAutosave();
        }
        
    
    }

    private void WorldView_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_editorStateInitialized) return;
        FinalizePointerInteractions();
    }

    private void FinalizePointerInteractions(bool preserveDrawingAxis = false)
    {
        if (_selectionDrag is not null)
            EndSelectionHandleDrag();

        if (_rightDragging)
        {
            Point finalPoint = _isInteractive && !_interactiveMenuOpen
                ? RendererViewportCenter
                : _lastPreviewPoint;
            if (!UsesHoldRepeat) HandlePlaceMovement(finalPoint);
            _rightDragging = false;
            _lastSmallPlaceCell = null;
            if (_smallBlocksMode || _smallPlaceStrokeCells.Count > 0)
                CommitSmallPlaceStroke();
            else
                CommitActiveVoxelStroke();
        }

        if (_leftDragging)
        {
            _leftDragging = false;
            _lastSmallBreakCell = null;
            CommitActiveVoxelStroke();
        }

        if (_smallPlaceStrokeCells.Count > 0)
            CommitSmallPlaceStroke();

        if (_isOrbiting)
        {
            _isOrbiting = false;
            FlushOrbitCameraUpdate();
        }

        if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
        {
            _strokeUndoCaptured = false;
            if (!preserveDrawingAxis) _drawingAxis = null;
            _editTimer.Stop();
        }
        else
        {
            _lastEditTick = DateTime.UtcNow;
            _editTimer.Start();
        }

        // A deliberate menu-close capture release must preserve the down transition
        // that is currently being handled. All other capture/focus losses invalidate it.
        if (!_preservePointerButtonStateOnCaptureLoss)
            _pointerButtonEventGate.Reset();
    }

    private void WorldView_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        WorldView_MouseWheelCore(e.Delta);
        e.Handled = true;
    }

    private void WorldView_MouseWheelCore(double delta)
    {
        if (!_editorStateInitialized) return;
        if (_interactiveMenuOpen) return;
        if (_isInteractive)
        {
            if (delta != 0) CycleSelectedBlock(delta < 0 ? 1 : -1);
            return;
        }
        _distance = Math.Clamp(_distance * (delta > 0 ? 0.88 : 1.14), 3.5, 500);
        ScheduleOrbitCameraUpdate();
    }

    private void WorldView_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isInteractive && !_rightDragging && !_leftDragging)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
        }
    }

}
